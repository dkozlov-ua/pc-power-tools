using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace PcPowerTools.Core
{
    /// <summary>A UPS that can be chosen: what names it on the network, and what UPS Tools calls it.</summary>
    public sealed record UpsChoice(string Key, string Title);

    /// <summary>What the window shows about the UPS.</summary>
    public sealed class UpsState
    {
        /// <summary>A sharing code is saved. The code itself is never sent to a client.</summary>
        public bool HasCode { get; set; }

        /// <summary>The UPSes that devices with the code have paired.</summary>
        public List<UpsChoice> Found { get; set; } = [];

        /// <summary>The chosen UPS has mains power, as last read; null before the first reading.</summary>
        public bool? GridPresent { get; set; }

        /// <summary>The latest reading of the chosen UPS succeeded: <see cref="GridPresent"/> is current, not just the last known.</summary>
        public bool IsAnswering { get; set; }

        /// <summary>The device the chosen UPS is read through.</summary>
        public string? Via { get; set; }

        /// <summary>Why nothing is found, or why the chosen UPS does not answer.</summary>
        public string? Problem { get; set; }

        internal bool SameAs(UpsState other) =>
            (HasCode, GridPresent, IsAnswering, Via, Problem) ==
            (other.HasCode, other.GridPresent, other.IsAnswering, other.Via, other.Problem) &&
            Found.SequenceEqual(other.Found);
    }

    /// <summary>Follows the UPS chosen in the settings (<see cref="AppSettings.UpsKey"/>), without ever controlling it.</summary>
    public interface IUpsWatcher : IDisposable
    {
        UpsState State { get; }

        /// <summary>
        /// The chosen UPS runs on its battery, as last known: when it stops answering this stays
        /// what it was, and before its first reading it is false.
        /// </summary>
        bool IsGridLost { get; }

        /// <summary><see cref="State"/> changed. Raised on any thread.</summary>
        event Action? Changed;

        /// <summary><see cref="IsGridLost"/> changed. Raised on any thread, after <see cref="Changed"/>.</summary>
        event Action? GridChanged;

        void Start();

        /// <summary>Saves the sharing code, or forgets it when blank. Returns why it could not; null when it did.</summary>
        string? SetCode(string? code);
    }

    /// <summary>Checking and saving a sharing code, the same for the real and the simulated watcher.</summary>
    internal static class UpsCodes
    {
        public const string NotACode = "That is not a sharing code. UPS Tools shows it under Configuration, Network sharing: 16 letters and digits.";

        /// <summary>Saves what the user entered; <paramref name="code"/> is what was saved, null when it was cleared.</summary>
        public static string? TrySave(UpsCodeStore store, string? entered, out string? code)
        {
            code = null;
            if (!string.IsNullOrWhiteSpace(entered) && (code = UpsSharingCode.Normalize(entered)) == null) return NotACode;
            try
            {
                store.Save(code);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Log.Error($"UpsCodes: the sharing code was not saved: {ex.Message}");
                return $"The sharing code could not be saved: {ex.Message}";
            }
        }
    }
}
