using System;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>
    /// <c>PcPowerTools.exe --profile-set &lt;name&gt;</c> (or <c>--profile-set-for &lt;source&gt;</c>, the
    /// profile linked to a power source), from a script, a hotkey tool or a launcher:
    /// the launch asks the service to switch to the profile and waits until its commands have
    /// run, so its exit code says how that went. Anyone signed in may switch profiles: it only
    /// chooses among the commands the settings already hold.
    /// </summary>
    public static class ProfileCommandChannel
    {
        public const int ExitApplied = 0;
        public const int ExitInvalidArguments = 1;
        public const int ExitUnknownProfile = 2;
        public const int ExitCommandFailed = 3;
        public const int ExitUnreachable = 4;
        public const int ExitSuperseded = 5;

        private const int MaxNameChars = 1024;

        public static int ExitCode(ApplyOutcome? outcome) => outcome switch
        {
            ApplyOutcome.Succeeded => ExitApplied,
            ApplyOutcome.UnknownProfile => ExitUnknownProfile,
            ApplyOutcome.Failed => ExitCommandFailed,
            ApplyOutcome.Superseded => ExitSuperseded,
            _ => ExitUnreachable,
        };

        /// <summary>
        /// Asks the service on <paramref name="pipeName"/> to apply <paramref name="profileName"/>
        /// and waits for the result; null when no service answered within
        /// <paramref name="connectTimeout"/>, or it stopped answering.
        /// </summary>
        public static Task<ApplyResult?> SendAsync(string profileName, TimeSpan connectTimeout, string pipeName, bool verifyServer) =>
            RequestAsync(new ServiceRequest { Type = ServiceRequest.ApplyByNameType, Profile = OneLine(profileName) },
                connectTimeout, pipeName, verifyServer);

        /// <summary>
        /// <c>--profile-set-for</c>: like <see cref="SendAsync"/>, for the profile linked to
        /// <paramref name="source"/>; <see cref="ApplyOutcome.UnknownProfile"/> when none is.
        /// </summary>
        public static Task<ApplyResult?> SendForSourceAsync(PowerSource source, TimeSpan connectTimeout, string pipeName, bool verifyServer) =>
            RequestAsync(new ServiceRequest { Type = ServiceRequest.ApplyBySourceType, Source = source },
                connectTimeout, pipeName, verifyServer);

        private static async Task<ApplyResult?> RequestAsync(ServiceRequest request, TimeSpan connectTimeout, string pipeName, bool verifyServer)
        {
            using ServiceClient? client = await ServiceClient.ConnectAsync(pipeName, connectTimeout, verifyServer).ConfigureAwait(false);
            if (client == null) return null;
            client.Start();
            ServiceMessage? reply = await client.RequestAsync(request, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            if (reply?.Outcome is not { } outcome)
            {
                if (reply?.Error != null) Log.Error($"ProfileCommandChannel: the service answered: {reply.Error}");
                return null;
            }
            return new ApplyResult(outcome, OneLine(reply.Message ?? string.Empty));
        }

        internal static string OneLine(string text)
        {
            string line = text.Replace('\r', ' ').Replace('\n', ' ');
            return line.Length > MaxNameChars ? line[..MaxNameChars] : line;
        }
    }
}
