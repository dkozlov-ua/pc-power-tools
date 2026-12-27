using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The service's named pipe: how the window, the administrator window and
    /// <c>PcPowerTools.exe --profile-set</c>/<c>--profile-set-for</c> talk to PcPowerTools.Service. Each message is one line of
    /// JSON. A client sends <see cref="ServiceRequest"/>s, each with an id of its own choosing,
    /// and gets one <see cref="ServiceMessage"/> of type <see cref="ServiceMessage.ReplyType"/>
    /// for each, carrying that id; requests are served at once, so the replies may come in any
    /// order. After a <see cref="ServiceRequest.SubscribeType"/> it also gets
    /// <see cref="ServiceMessage.StateType"/> messages whenever the state changes and
    /// <see cref="ServiceMessage.NotificationType"/> messages to show.
    /// </summary>
    public static class ServiceProtocol
    {
        /// <summary>The installed service's name with the Service Control Manager.</summary>
        public const string ServiceName = "PcPowerTools";

        /// <summary>Held by the service process for its whole life: the setup waits on it before it replaces the files.</summary>
        public const string ProcessMutexName = @"Global\PcPowerTools-Service";

        /// <summary>The pipe of the service, or of a console-mode service for the named <see cref="AppInstance"/>.</summary>
        public static string PipeName(string instanceSuffix) => "PcPowerTools" + instanceSuffix + "-Service";

        /// <summary>One line holds at most this: the settings with every script at its largest fit.</summary>
        internal const int MaxLineBytes = 16 * 1024 * 1024;

        public static readonly JsonSerializerOptions Json = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        };

        public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, Json);

        public static T? Deserialize<T>(string line) => JsonSerializer.Deserialize<T>(line, Json);
    }

    /// <summary>Reads lines of at most <see cref="ServiceProtocol.MaxLineBytes"/> from a stream.</summary>
    internal sealed class LineReader(Stream stream) : IDisposable
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private readonly MemoryStream _line = new();
        private int _start;
        private int _end;

        /// <summary>The next line, without its line end; null at the end of the stream.</summary>
        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (newline >= 0)
                {
                    _line.Write(_buffer, _start, newline - _start);
                    _start = newline + 1;
                    string line = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).TrimEnd('\r');
                    _line.SetLength(0);
                    return line;
                }
                _line.Write(_buffer, _start, _end - _start);
                _start = _end = 0;
                if (_line.Length > ServiceProtocol.MaxLineBytes) throw new InvalidDataException("A message is too long.");
                int read = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) return null;
                _end = read;
            }
        }

        public void Dispose() => _line.Dispose();
    }

    /// <summary>What a client asks of the service.</summary>
    public sealed class ServiceRequest
    {
        /// <summary>Answered with the client's <see cref="ClientRights"/> and the service's version.</summary>
        public const string HelloType = "Hello";
        /// <summary>Answered with the state; from then on the state and notifications follow as they change.</summary>
        public const string SubscribeType = "Subscribe";
        /// <summary>Switches to <see cref="Profile"/> (an id); answered once its commands have run.</summary>
        public const string ApplyType = "Apply";
        /// <summary><c>--profile-set</c>: switches to the profile named <see cref="Profile"/> (or with that id).</summary>
        public const string ApplyByNameType = "ApplyByName";
        /// <summary><c>--profile-set-for</c>: switches to the profile linked to <see cref="Source"/>, changing no link.</summary>
        public const string ApplyBySourceType = "ApplyBySource";
        /// <summary>Reads the power source now, like the window's Detect.</summary>
        public const string DetectType = "Detect";
        /// <summary>Replaces the settings with <see cref="Settings"/>, built on <see cref="BaseRevision"/>.</summary>
        public const string UpdateType = "Update";
        /// <summary>Saves <see cref="UpsCode"/>, UPS Tools' sharing code, or forgets it when that is null.</summary>
        public const string SetUpsCodeType = "SetUpsCode";

        public int Id { get; set; }

        public string Type { get; set; } = string.Empty;

        public string? Profile { get; set; }

        public PowerSource? Source { get; set; }

        public AppSettings? Settings { get; set; }

        public long BaseRevision { get; set; }

        /// <summary>Only ever sent to the service: it never sends the code back, and never logs it.</summary>
        public string? UpsCode { get; set; }
    }

    /// <summary>What the service sends: a reply to a request, the state, or a notification to show.</summary>
    public sealed class ServiceMessage
    {
        public const string ReplyType = "Reply";
        public const string StateType = "State";
        public const string NotificationType = "Notification";

        public string Type { get; set; } = string.Empty;

        /// <summary>The request a reply answers.</summary>
        public int Id { get; set; }

        /// <summary>Why the request was not done; null when it was.</summary>
        public string? Error { get; set; }

        /// <summary>An update was built on settings that have changed since: <see cref="State"/> has the latest.</summary>
        public bool Conflict { get; set; }

        public ApplyOutcome? Outcome { get; set; }

        public string? Message { get; set; }

        public PowerSource? Source { get; set; }

        public string? SourceProblem { get; set; }

        public ClientRights? Rights { get; set; }

        public string? Version { get; set; }

        public ServiceState? State { get; set; }

        public string? Title { get; set; }

        public string? Text { get; set; }
    }

    /// <summary>Everything the window shows: the settings and what the service is doing.</summary>
    public sealed class ServiceState
    {
        public long Revision { get; set; }

        public AppSettings Settings { get; set; } = new();

        /// <summary>Why the settings are not what the file says, or cannot be saved.</summary>
        public string? SettingsProblem { get; set; }

        public PowerSource? Source { get; set; }

        public string? SourceProblem { get; set; }

        public ApplyStatus Status { get; set; } = ApplyStatus.None;

        public UpsState Ups { get; set; } = new();

        /// <summary>Elevated commands that would be refused, and why.</summary>
        public List<CommandWarning> Warnings { get; set; } = [];

        /// <summary>The folder with settings.json and the service's log.</summary>
        public string DataFolder { get; set; } = string.Empty;

        /// <summary>The scripts folder, %PCPOWERTOOLS_SCRIPTS%.</summary>
        public string ScriptsFolder { get; set; } = string.Empty;
    }

    /// <summary>
    /// An elevated command the service would refuse to run (<see cref="ElevatedCommandCheck"/>):
    /// step <see cref="Step"/> (from 0) of profile <see cref="ProfileId"/>, or the detection
    /// command when <see cref="ProfileId"/> is null.
    /// </summary>
    public sealed record CommandWarning(string? ProfileId, int Step, string Message);
}
