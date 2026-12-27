using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PcPowerTools.Core;

namespace PcPowerTools.Tests
{
    /// <summary>A UPS whose state a test sets, for the controller, the service and the view models.</summary>
    internal sealed class FakeUps : IUpsWatcher
    {
        public UpsState State { get; set; } = new();
        public bool IsGridLost => State.GridPresent == false;
        public string? Refusal { get; set; }
        public List<string?> Codes { get; } = [];
        public event Action? Changed;
        public event Action? GridChanged;

        public void Set(bool? grid, bool answering = true)
        {
            State = new UpsState { HasCode = true, GridPresent = grid, IsAnswering = answering, Via = "DESK", Found = [new UpsChoice("ups/1", "Desk UPS")] };
            Changed?.Invoke();
            GridChanged?.Invoke();
        }

        public void Start()
        {
        }

        public string? SetCode(string? code)
        {
            if (Refusal != null) return Refusal;
            Codes.Add(code);
            State = new UpsState { HasCode = !string.IsNullOrWhiteSpace(code), Found = State.Found };
            Changed?.Invoke();
            return null;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Hands the listener the datagrams a test makes.</summary>
    internal sealed class FakeUpsDiscovery : IUpsDiscovery
    {
        public event Action<byte[], IPAddress>? Received;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }

        public void Say(byte[] datagram) => Received?.Invoke(datagram, IPAddress.Loopback);

        public void Start() => Started = true;

        public void Refresh()
        {
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// A device running UPS Tools, as far as a listener sees it: announcements sealed as UPS Tools
    /// does, and its readings over TCP on the loopback address.
    /// </summary>
    internal sealed class FakeUpsSharer : IDisposable
    {
        public const string Code = "7KQ2-M9XD-4FTB-R1WE";
        public const string Ups = "bluetti-ble/00:11:22:33:44:55";

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private readonly string _run = Guid.NewGuid().ToString("N");
        private readonly object _sync = new();
        private long _seq;
        private object? _reading;
        private int _connections;

        public FakeUpsSharer(string instance = "instance-1", string pc = "DESK")
        {
            Instance = instance;
            Pc = pc;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Instance { get; }
        public string Pc { get; }
        public int Connections => Volatile.Read(ref _connections);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Grid(bool? present) => Publish(new { Status = present == null ? new { GridPresent = (bool?)null } : new { GridPresent = present } });

        public void FailToRead() => Publish(new { Error = "Bluetooth" });

        private void Publish(object reading)
        {
            lock (_sync)
            {
                _seq++;
                _reading = reading;
            }
        }

        public byte[] Announce(UpsRole role = UpsRole.Holding, bool bye = false, string code = Code, string ups = Ups) =>
            Seal(new
            {
                Port,
                SentMs = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                Upses = bye ? [] : new[] { new { Key = ups, Title = "Desk UPS", Role = (int)role, Online = true } },
                Bye = bye,
            }, code);

        private byte[] Seal(object body, string code)
        {
            var keys = new UpsSharingKeys(UpsSharingCode.Normalize(code)!);
            byte[] header = JsonSerializer.SerializeToUtf8Bytes(new { Instance, Pc });
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(body);
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)header.Length);
            byte[] readable = [.. "UPSD\x01"u8, .. keys.Fingerprint, .. length, .. header];
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            var sealedBody = new byte[clear.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(keys.Discovery, 16)) aes.Encrypt(nonce, clear, sealedBody, tag, readable);
            return [.. readable, .. nonce, .. sealedBody, .. tag];
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    lock (_clients) _clients.Add(client);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                byte[] theirs = (await ReadFrame(stream)).Payload[5..];
                byte[] mine = RandomNumberGenerator.GetBytes(32);
                await WriteFrame(stream, 0, [.. "UPST\x01"u8, .. mine]);
                byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, new UpsSharingKeys(UpsSharingCode.Normalize(Code)!).Link, 64,
                    [.. theirs, .. mine], "UpsTools sharing v1"u8.ToArray());
                using var receive = new AesGcm(keys.AsSpan(0, 32), 16);
                using var send = new AesGcm(keys.AsSpan(32, 32), 16);
                for (ulong n = 0; ; n++)
                {
                    var nonce = new byte[12];
                    BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), n);
                    byte[] frame = (await ReadFrame(stream)).Payload;
                    var request = new byte[frame.Length - 16];
                    receive.Decrypt(nonce, frame.AsSpan(0, request.Length), frame.AsSpan(request.Length), request);
                    byte[] answer = Encoding.UTF8.GetBytes(await AnswerAsync(JsonDocument.Parse(request).RootElement));
                    var sealedAnswer = new byte[answer.Length + 16];
                    send.Encrypt(nonce, answer, sealedAnswer.AsSpan(0, answer.Length), sealedAnswer.AsSpan(answer.Length));
                    await WriteFrame(stream, 1, sealedAnswer);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        /// <summary>The latest reading once it is newer than the one asked with, as UPS Tools answers "next".</summary>
        private async Task<string> AnswerAsync(JsonElement request)
        {
            if (request.GetProperty("Op").GetString() != "next" || request.GetProperty("Ups").GetString() != Ups) return "{\"Missing\":true}";
            long have = request.TryGetProperty("Seq", out JsonElement seq) ? seq.GetInt64() : 0;
            while (true)
            {
                lock (_sync)
                {
                    if (_seq > have)
                    {
                        var answer = JsonSerializer.SerializeToNode(_reading)!.AsObject();
                        answer["Run"] = _run;
                        answer["Seq"] = _seq;
                        answer["PeriodSeconds"] = 30;
                        return answer.ToJsonString();
                    }
                }
                await Task.Delay(10, _stop.Token);
            }
        }

        private async Task<(byte Type, byte[] Payload)> ReadFrame(NetworkStream stream)
        {
            var length = new byte[4];
            await stream.ReadExactlyAsync(length, _stop.Token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
            await stream.ReadExactlyAsync(body, _stop.Token);
            return (body[0], body[1..]);
        }

        private async Task WriteFrame(NetworkStream stream, byte type, byte[] payload)
        {
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, payload.Length + 1);
            await stream.WriteAsync((byte[])[.. length, type, .. payload], _stop.Token);
        }

        /// <summary>Drops the links there are; it goes on accepting new ones.</summary>
        public void DropLinks()
        {
            lock (_clients)
            {
                foreach (TcpClient client in _clients) client.Dispose();
                _clients.Clear();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Dispose();
            DropLinks();
            _stop.Dispose();
        }
    }
}
