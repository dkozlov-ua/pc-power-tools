using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    // The listening half of UPS Tools' network sharing (https://github.com/dkozlov-ua/ups-tools,
    // src/UpsTools.Core/Sharing), ported: the wire format is defined there, and UpsSharingTests
    // pin this copy to bytes that UPS Tools itself made. Only what a listener needs is here:
    // nothing in this app can announce itself, so UPS Tools never counts it among the devices
    // that may connect to a UPS.

    /// <summary>
    /// UPS Tools' sharing code: 16 characters of Crockford's base32, from which every key is
    /// derived. Whoever has it can read the UPSes and also pose as a device that shares them, so
    /// it is stored encrypted (<see cref="UpsCodeStore"/>) and never sent to a client.
    /// </summary>
    internal static class UpsSharingCode
    {
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        private const int Length = 16;

        /// <summary>The code without spaces and dashes, in upper case, O read as 0 and I or L as 1; null when it is not one.</summary>
        public static string? Normalize(string? text)
        {
            if (text is null) return null;
            var code = new StringBuilder(Length);
            foreach (char c in text.Trim().ToUpperInvariant())
            {
                if (c is ' ' or '-') continue;
                char digit = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
                if (!Alphabet.Contains(digit) || code.Length == Length) return null;
                code.Append(digit);
            }
            return code.Length == Length ? code.ToString() : null;
        }
    }

    /// <summary>What a sharing code opens: the announcements and the links of the devices that have it.</summary>
    internal sealed class UpsSharingKeys
    {
        public UpsSharingKeys(string normalizedCode)
        {
            Link = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(normalizedCode), 32,
                salt: "UpsTools sharing code"u8.ToArray(), info: []);
            Discovery = HKDF.DeriveKey(HashAlgorithmName.SHA256, Link, 32, salt: [], info: "UpsTools discovery v1"u8.ToArray());
            Fingerprint = HMACSHA256.HashData(Link, "UpsTools fingerprint"u8)[..UpsAnnouncement.FingerprintLength];
        }

        public byte[] Link { get; }
        public byte[] Discovery { get; }
        public byte[] Fingerprint { get; }
    }

    /// <summary>What a device does with a UPS it has paired. The numbers are the wire format.</summary>
    internal enum UpsRole
    {
        Wanting = 0,
        /// <summary>Connected to it: the others read it through this device.</summary>
        Holding = 1,
        Watching = 2,
        Resting = 3,
    }

    internal sealed class AnnouncedUps
    {
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public UpsRole Role { get; set; }
        /// <summary>For <see cref="UpsRole.Holding"/>: its last read succeeded.</summary>
        public bool Online { get; set; }
    }

    /// <summary>
    /// What each device running UPS Tools multicasts every 5 s: its TCP port and what it does with
    /// each UPS, sealed with AES-GCM under the code's key. Its name and a fingerprint of the code
    /// are readable without it.
    /// </summary>
    internal sealed record UpsAnnouncement(string Instance, string Pc, int Port, IReadOnlyList<AnnouncedUps> Upses, bool Bye)
    {
        internal const int FingerprintLength = 8;
        private const int NonceLength = 12;
        private const int TagLength = 16;
        private static readonly byte[] Magic = "UPSD\x01"u8.ToArray();

        /// <summary>One older than this (by the sender's clock) is ignored: it was played back.</summary>
        internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

        private sealed class Header
        {
            public string? Instance { get; set; }
            public string? Pc { get; set; }
        }

        private sealed class Body
        {
            public int Port { get; set; }
            public long SentMs { get; set; }
            public List<AnnouncedUps>? Upses { get; set; }
            public bool Bye { get; set; }
        }

        /// <summary>
        /// The announcement in a datagram; null for one that is not, was changed or was played
        /// back, and for one sealed with another code (<paramref name="otherCode"/>).
        /// </summary>
        /// <remarks>
        /// Anyone on the network can send these to a process that runs as SYSTEM, so until the
        /// datagram has proved to come from a device with the code, only its lengths and the
        /// fingerprint are looked at: no JSON is parsed, the readable header's included.
        /// </remarks>
        public static UpsAnnouncement? Open(byte[] datagram, UpsSharingKeys keys, DateTimeOffset now, out bool otherCode)
        {
            otherCode = false;
            int headerStart = Magic.Length + FingerprintLength + 2;
            if (datagram.Length < headerStart || !datagram.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return null;
            int headerLength = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(Magic.Length + FingerprintLength));
            int bodyStart = headerStart + headerLength + NonceLength;
            if (datagram.Length < bodyStart + TagLength) return null;
            if (!datagram.AsSpan(Magic.Length, FingerprintLength).SequenceEqual(keys.Fingerprint))
            {
                otherCode = true;
                return null;
            }

            try
            {
                var clear = new byte[datagram.Length - bodyStart - TagLength];
                using (var aes = new AesGcm(keys.Discovery, TagLength))
                {
                    aes.Decrypt(datagram.AsSpan(headerStart + headerLength, NonceLength), datagram.AsSpan(bodyStart, clear.Length),
                        datagram.AsSpan(datagram.Length - TagLength), clear, datagram.AsSpan(0, headerStart + headerLength));
                }
                var header = JsonSerializer.Deserialize<Header>(datagram.AsSpan(headerStart, headerLength), UpsSharingJson.Options);
                var body = JsonSerializer.Deserialize<Body>(clear, UpsSharingJson.Options);
                if (header?.Instance is null || header.Pc is null || body is null) return null;
                if ((now - DateTimeOffset.FromUnixTimeMilliseconds(body.SentMs)).Duration() > MaxAge) return null;
                if (!body.Bye && body.Port is < 1 or > 65535) return null;
                var upses = (body.Upses ?? []).FindAll(u => !string.IsNullOrWhiteSpace(u?.Key));
                return new UpsAnnouncement(header.Instance, header.Pc, body.Port, upses, body.Bye);
            }
            catch (Exception ex) when (ex is JsonException or CryptographicException or ArgumentException)
            {
                return null;
            }
        }
    }

    internal sealed class UpsReadingRequest
    {
        public const string Next = "next";

        public string Op { get; set; } = Next;
        /// <summary>Who asks, for UPS Tools' log.</summary>
        public string? From { get; set; }
        public string? Ups { get; set; }
        /// <summary>With <see cref="Seq"/>: the reading already here; the answer waits for a newer one.</summary>
        public string? Run { get; set; }
        public long Seq { get; set; }
        public int WaitSeconds { get; set; }
    }

    internal sealed class UpsReadingResponse
    {
        /// <summary>The device is not connected to the UPS any more.</summary>
        public bool Missing { get; set; }
        public string? Run { get; set; }
        /// <summary>0: no newer reading yet.</summary>
        public long Seq { get; set; }
        public UpsReadingStatus? Status { get; set; }
        /// <summary>Why the device could not read the UPS.</summary>
        public string? Error { get; set; }
        public int PeriodSeconds { get; set; }
    }

    /// <summary>The part of UPS Tools' UpsStatus that matters here.</summary>
    internal sealed class UpsReadingStatus
    {
        /// <summary>Mains power is present at the UPS's input; null when the UPS does not say.</summary>
        public bool? GridPresent { get; set; }
    }

    internal static class UpsSharingJson
    {
        public static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    }

    /// <summary>The link to a device that shares a UPS failed, or said something unexpected.</summary>
    internal sealed class UpsLinkException(string message, Exception? inner = null) : IOException(message, inner);

    /// <summary>
    /// A link to the device connected to the UPS: frames over TCP, sealed with AES-GCM under keys
    /// derived from the code and both ends' random bytes, so neither end can be posed as without
    /// the code. Only the asking end is implemented.
    /// </summary>
    internal sealed class UpsLink : IDisposable
    {
        private const int MaxFrame = 256 * 1024;
        private const int RandomLength = 32;
        private const int TagLength = 16;
        private const byte HelloFrame = 0;
        private const byte SealedFrame = 1;
        private const byte RefusedFrame = 2;
        private static readonly byte[] Magic = "UPST\x01"u8.ToArray();
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly AesGcm _send;
        private readonly AesGcm _receive;
        private ulong _sent;
        private ulong _received;

        private UpsLink(TcpClient tcp, byte[] keys)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
            _send = new AesGcm(keys.AsSpan(0, 32), TagLength);
            _receive = new AesGcm(keys.AsSpan(32, 32), TagLength);
        }

        public static async Task<UpsLink> ConnectAsync(IPAddress address, int port, UpsSharingKeys keys, CancellationToken cancellationToken)
        {
            TcpClient? tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ConnectTimeout);
            try
            {
                await tcp.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
                NetworkStream stream = tcp.GetStream();
                byte[] mine = RandomNumberGenerator.GetBytes(RandomLength);
                await WriteFrameAsync(stream, HelloFrame, [.. Magic, .. mine], limit.Token).ConfigureAwait(false);
                var (type, hello) = await ReadFrameAsync(stream, limit.Token).ConfigureAwait(false);
                if (type != HelloFrame || hello.Length != Magic.Length + RandomLength || !hello.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                    throw new UpsLinkException("it isn't a version of UPS Tools this app can read");
                byte[] theirs = hello[Magic.Length..];
                var link = new UpsLink(tcp, HKDF.DeriveKey(HashAlgorithmName.SHA256, keys.Link, 64,
                    salt: [.. mine, .. theirs], info: "UpsTools sharing v1"u8.ToArray()));
                tcp = null; // the link's now
                return link;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new UpsLinkException("it didn't answer");
            }
            catch (SocketException ex)
            {
                throw new UpsLinkException($"it can't be reached ({ex.SocketErrorCode})", ex);
            }
            catch (IOException ex) when (ex is not UpsLinkException)
            {
                throw new UpsLinkException("the link to it was lost", ex);
            }
            finally
            {
                tcp?.Dispose();
            }
        }

        /// <summary>Asks and waits for the answer, up to <paramref name="timeout"/>. One request at a time.</summary>
        public async Task<UpsReadingResponse> AskAsync(UpsReadingRequest request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                byte[] message = JsonSerializer.SerializeToUtf8Bytes(request, UpsSharingJson.Options);
                var frame = new byte[message.Length + TagLength];
                _send.Encrypt(Nonce(_sent++), message, frame.AsSpan(0, message.Length), frame.AsSpan(message.Length));
                await WriteFrameAsync(_stream, SealedFrame, frame, limit.Token).ConfigureAwait(false);

                var (type, answer) = await ReadFrameAsync(_stream, limit.Token).ConfigureAwait(false);
                if (type == RefusedFrame) throw new UpsLinkException("it has another sharing code");
                if (type != SealedFrame || answer.Length < TagLength) throw new UpsLinkException("it sent something unexpected");
                var clear = new byte[answer.Length - TagLength];
                _receive.Decrypt(Nonce(_received++), answer.AsSpan(0, clear.Length), answer.AsSpan(clear.Length), clear);
                return JsonSerializer.Deserialize<UpsReadingResponse>(clear, UpsSharingJson.Options)
                    ?? throw new UpsLinkException("it sent something unexpected");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new UpsLinkException("it stopped answering");
            }
            catch (CryptographicException ex)
            {
                throw new UpsLinkException("it has another sharing code", ex);
            }
            catch (JsonException ex)
            {
                throw new UpsLinkException("it sent something unexpected", ex);
            }
            catch (IOException ex) when (ex is not UpsLinkException)
            {
                throw new UpsLinkException("the link to it was lost", ex);
            }
        }

        private static byte[] Nonce(ulong counter)
        {
            var nonce = new byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
            return nonce;
        }

        private static async Task WriteFrameAsync(Stream stream, byte type, byte[] payload, CancellationToken cancellationToken)
        {
            var frame = new byte[4 + 1 + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length + 1);
            frame[4] = type;
            payload.CopyTo(frame, 5);
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<(byte Type, byte[] Payload)> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
        {
            try
            {
                var header = new byte[4];
                await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length is < 1 or > MaxFrame) throw new UpsLinkException("it sent something unexpected");
                var body = new byte[length];
                await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
                return (body[0], body[1..]);
            }
            catch (IOException ex) when (ex is not UpsLinkException)
            {
                throw new UpsLinkException("the link to it was lost", ex);
            }
        }

        public void Dispose()
        {
            _send.Dispose();
            _receive.Dispose();
            _stream.Dispose();
            _tcp.Dispose();
        }
    }
}
