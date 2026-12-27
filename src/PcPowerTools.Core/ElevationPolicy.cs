using System;
using System.Collections.Generic;
using System.Linq;

namespace PcPowerTools.Core
{
    /// <summary>What a client of the service may do, from its Windows token (<see cref="ClientIdentity"/>).</summary>
    public enum ClientRights
    {
        /// <summary>Read the state and switch profiles: any signed-in user, and <c>--profile-set</c>.</summary>
        Use = 0,
        /// <summary>Also change the settings, except what runs with administrator rights: an administrator's account, unelevated.</summary>
        Edit = 1,
        /// <summary>Change everything: an elevated client, which is the administrator window.</summary>
        Admin = 2,
    }

    /// <summary>
    /// Who may change what. The service runs elevated commands with the signed-in user's
    /// administrator rights, so whatever decides what those commands are must take
    /// administrator rights to change: an elevated command's command line, its timeout and its
    /// place among the profile's other elevated commands, the name of a profile that has any
    /// (elevated commands see it as %PCPOWERTOOLS_PROFILE_NAME%, and a quote or a semicolon in it
    /// could change what a PowerShell line does), an elevated detection command, and every
    /// stored script (any of which an elevated command may run). Anything else, a client
    /// without them may change: names, colours, links, unelevated commands. It may also take
    /// an elevated command away (or turn it into an unelevated one) and delete a script, which
    /// at worst stops something from running; it can never add to or alter what runs elevated.
    /// </summary>
    public static class ElevationPolicy
    {
        public const string NeedsAccount = "Changing the settings needs an administrator's account.";

        public const string NeedsAdministrator =
            "Only the administrator window can add or change commands that run as administrator, and stored scripts.";

        /// <summary>Why <paramref name="rights"/> may not turn <paramref name="current"/> into <paramref name="proposed"/>; null when they may.</summary>
        public static string? Check(AppSettings current, AppSettings proposed, ClientRights rights)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(proposed);
            if (rights >= ClientRights.Admin) return null;
            if (rights < ClientRights.Edit) return NeedsAccount;
            return AddsElevatedWork(current, proposed) ? NeedsAdministrator : null;
        }

        /// <summary>
        /// True when <paramref name="proposed"/> would run anything with administrator rights that
        /// <paramref name="current"/> would not: in any profile, its elevated commands must be what
        /// they were, in the same order, with some perhaps removed.
        /// </summary>
        public static bool AddsElevatedWork(AppSettings current, AppSettings proposed)
        {
            foreach (PowerProfile profile in proposed.Profiles)
            {
                PowerProfile? before = current.Find(profile.Id);
                List<(string Command, int Timeout)> elevated = ElevatedSteps(profile);
                if (!IsSubsequence(elevated, before == null ? [] : ElevatedSteps(before))) return true;
                if (elevated.Count > 0 && !string.Equals(before?.Name, profile.Name, StringComparison.Ordinal)) return true;
            }

            if (proposed.SourceDetectionElevated && !string.IsNullOrWhiteSpace(proposed.SourceDetectionCommand) &&
                !(current.SourceDetectionElevated &&
                  string.Equals(current.SourceDetectionCommand, proposed.SourceDetectionCommand, StringComparison.Ordinal)))
            {
                return true;
            }

            // Every script may be run by an elevated command, whatever its name.
            foreach (StoredScript script in proposed.Scripts)
            {
                bool existed = current.Scripts.Any(s =>
                    string.Equals(s.Name, script.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Content, script.Content, StringComparison.Ordinal));
                if (!existed) return true;
            }
            return false;
        }

        /// <summary>The commands of a profile that run elevated, as what decides what they do: the line and the timeout.</summary>
        private static List<(string Command, int Timeout)> ElevatedSteps(PowerProfile profile) =>
            profile.Steps
                .Where(s => s.RunElevated && !string.IsNullOrWhiteSpace(s.Command))
                .Select(s => (s.Command, s.TimeoutSeconds))
                .ToList();

        private static bool IsSubsequence(List<(string Command, int Timeout)> part, List<(string Command, int Timeout)> whole)
        {
            int at = 0;
            foreach (var step in part)
            {
                while (at < whole.Count && whole[at] != step) at++;
                if (at == whole.Count) return false;
                at++;
            }
            return true;
        }
    }
}
