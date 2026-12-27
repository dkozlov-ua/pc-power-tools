using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PcPowerTools.Core
{
    /// <summary>
    /// settings.json: the profiles, which one is active, the power-source links and the options.
    ///
    /// <see cref="Current"/> is a snapshot that is never changed: <see cref="TryUpdate"/> edits a
    /// copy, normalizes it, writes it atomically and only then publishes it, so a reader on any
    /// thread always sees a whole, valid, saved state. <see cref="Changed"/> follows every saved
    /// change, on the thread that made it.
    ///
    /// A file that cannot be read is copied aside (settings.json.bak-...) and replaced by the
    /// defaults on the next save, so a bad edit by hand loses nothing. A file from a newer
    /// version is never overwritten: the app runs on it read-only until that version is back.
    ///
    /// The store lives in the service. Every saved change raises <see cref="Revision"/>, so a
    /// client that proposes whole settings (<see cref="TryReplace"/>) built them from what is
    /// still the latest, and an older proposal is turned away as a conflict rather than undoing
    /// a change it never saw.
    /// </summary>
    public sealed class SettingsStore
    {
        internal const long MaxFileBytes = 4 * 1024 * 1024;
        public const int MaxProfiles = 50;
        internal const int MaxSteps = 50;
        internal const int MaxNameLength = 40;
        internal const int MaxCommandLength = 8191; // cmd.exe's command-line limit
        internal const int MaxScripts = 50;
        internal const int MaxUpsKeyLength = 200;
        internal const int MaxUpsTitleLength = 80;

        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        private readonly object _sync = new();
        private readonly string _path;
        private AppSettings _current;
        private long _revision = 1;

        public SettingsStore(string? path = null)
        {
            _path = path ?? AppPaths.SettingsFile;
            _current = Load();
        }

        public event Action? Changed;

        /// <summary>The saved settings. Never modify it: change settings through <see cref="TryUpdate"/>.</summary>
        public AppSettings Current
        {
            get { lock (_sync) return _current; }
        }

        /// <summary>Counts saved changes since the service started; a proposal names the one it was built on.</summary>
        public long Revision
        {
            get { lock (_sync) return _revision; }
        }

        /// <summary>The settings and their revision, read together.</summary>
        public (AppSettings Settings, long Revision) Snapshot
        {
            get { lock (_sync) return (_current, _revision); }
        }

        public string FilePath => _path;

        /// <summary>True when settings.json existed when the app started (Start with Windows is turned on only for a fresh one).</summary>
        public bool LoadedExistingFile { get; private set; }

        /// <summary>Why the settings are not what the file says, or why they cannot be saved; null when all is well.</summary>
        public string? Problem { get; private set; }

        /// <summary>True when the file is from a newer version: nothing is saved over it.</summary>
        public bool IsReadOnly { get; private set; }

        /// <summary>
        /// Applies <paramref name="change"/> to a copy of the settings, saves it and publishes it.
        /// False, changing nothing, when the file cannot be written or is read-only.
        /// </summary>
        public bool TryUpdate(Action<AppSettings> change)
        {
            ArgumentNullException.ThrowIfNull(change);
            lock (_sync)
            {
                if (IsReadOnly)
                {
                    Log.Error("SettingsStore: not saved: settings.json is from a newer version.");
                    return false;
                }

                AppSettings next = Clone(_current);
                change(next);
                Normalize(next);
                switch (Save(next))
                {
                    case SaveResult.Unchanged: return true;
                    case SaveResult.Failed: return false;
                }
            }
            Changed?.Invoke();
            return true;
        }

        /// <summary>
        /// Replaces the settings with <paramref name="proposed"/> (normalized first), if they were
        /// built on <paramref name="baseRevision"/> and <paramref name="authorize"/>, shown the
        /// current and the normalized proposed settings, gives no reason to refuse them.
        /// </summary>
        public ReplaceResult TryReplace(AppSettings proposed, long baseRevision, Func<AppSettings, AppSettings, string?>? authorize = null)
        {
            ArgumentNullException.ThrowIfNull(proposed);
            lock (_sync)
            {
                if (IsReadOnly) return new ReplaceResult(ReplaceOutcome.Failed, Problem);
                if (baseRevision != _revision) return new ReplaceResult(ReplaceOutcome.Conflict, "The settings changed meanwhile.");

                AppSettings next = Clone(proposed);
                Normalize(next);
                if (authorize?.Invoke(_current, next) is { } refusal) return new ReplaceResult(ReplaceOutcome.Refused, refusal);
                switch (Save(next))
                {
                    case SaveResult.Unchanged: return new ReplaceResult(ReplaceOutcome.Saved, null);
                    case SaveResult.Failed: return new ReplaceResult(ReplaceOutcome.Failed, Problem);
                }
            }
            Changed?.Invoke();
            return new ReplaceResult(ReplaceOutcome.Saved, null);
        }

        private enum SaveResult
        {
            Saved,
            Unchanged,
            Failed,
        }

        /// <summary>Writes <paramref name="next"/> and publishes it. Call under the lock.</summary>
        private SaveResult Save(AppSettings next)
        {
            string json = JsonSerializer.Serialize(next, WriteOptions);
            if (json == JsonSerializer.Serialize(_current, WriteOptions)) return SaveResult.Unchanged;
            try
            {
                TextFileStore.WriteAtomic(_path, json, MaxFileBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.Error($"SettingsStore: could not save {_path}: {ex.Message}");
                Problem = $"Settings could not be saved: {ex.Message}";
                return SaveResult.Failed;
            }
            _current = next;
            _revision++;
            return SaveResult.Saved;
        }

        /// <summary>The settings of a first start: three empty profiles to fill in, linked to AC and battery.</summary>
        internal static AppSettings Defaults()
        {
            var silent = new PowerProfile { Name = "Silent", Color = ProfileColors.Palette[0] };
            var balanced = new PowerProfile { Name = "Balanced", Color = ProfileColors.Palette[1] };
            var performance = new PowerProfile { Name = "Performance", Color = ProfileColors.Palette[2] };
            return new AppSettings
            {
                Profiles = [silent, balanced, performance],
                ActiveProfileId = balanced.Id,
                AcProfileId = balanced.Id,
                BatteryProfileId = silent.Id,
            };
        }

        private AppSettings Load()
        {
            LoadedExistingFile = File.Exists(_path);
            if (!LoadedExistingFile) return Normalized(Defaults());

            try
            {
                string json = TextFileStore.ReadBounded(_path, MaxFileBytes, (int)MaxFileBytes);
                var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                }) as JsonObject ?? throw new JsonException("Settings must be a JSON object.");

                // The version first: a file from a newer version must never be written over,
                // even when the rest of it reads fine (or does not).
                foreach (var property in root)
                {
                    if (property.Key.Equals(nameof(AppSettings.SchemaVersion), StringComparison.OrdinalIgnoreCase) &&
                        property.Value is JsonValue version && version.TryGetValue(out int number) &&
                        number > AppSettings.CurrentSchemaVersion)
                    {
                        IsReadOnly = true;
                        Problem = "Settings are from a newer version of PC power tools; changes here are not saved.";
                        Log.Error($"SettingsStore: {_path} has schema {number}, newer than {AppSettings.CurrentSchemaVersion}; read-only.");
                    }
                }

                AppSettings loaded = root.Deserialize<AppSettings>(ReadOptions)
                    ?? throw new JsonException("Settings must be a JSON object.");
                return Normalized(loaded);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                           or InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                string? backup = TryBackup();
                Log.Error($"SettingsStore: could not read {_path} ({ex.Message}); starting from the defaults" +
                          (backup != null ? $", the file is kept as {backup}." : "."));
                Problem = backup != null
                    ? $"settings.json could not be read, so the defaults are used. The old file is {Path.GetFileName(backup)}."
                    : "settings.json could not be read, so the defaults are used.";
                return Normalized(Defaults());
            }
        }

        private string? TryBackup()
        {
            try
            {
                string backup = _path + $".bak-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Copy(_path, backup, overwrite: true);
                return backup;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error($"SettingsStore: could not back up {_path}: {ex.Message}");
                return null;
            }
        }

        private static AppSettings Normalized(AppSettings settings)
        {
            Normalize(settings);
            return settings;
        }

        /// <summary>
        /// Makes any settings consistent, whatever a hand-edited file holds: unique ids, colours
        /// that are colours, timeouts in range, links and the active profile pointing at profiles
        /// that exist. Names and commands are kept as typed (a name being retyped may be empty
        /// for a moment), only bounded; a name loses the characters it may not hold
        /// (<see cref="ProfileNames"/>, <see cref="ScriptNames"/>).
        /// </summary>
        internal static void Normalize(AppSettings settings)
        {
            settings.SchemaVersion = Math.Max(settings.SchemaVersion, AppSettings.CurrentSchemaVersion);
            settings.Profiles = (settings.Profiles ?? []).Where(p => p != null).Take(MaxProfiles).ToList();
            settings.SourceDetectionCommand = Bound(settings.SourceDetectionCommand, MaxCommandLength);
            settings.UpsKey = string.IsNullOrWhiteSpace(settings.UpsKey) || settings.UpsKey.Length > MaxUpsKeyLength ? null : settings.UpsKey;
            settings.UpsTitle = settings.UpsKey == null ? null : Bound(settings.UpsTitle, MaxUpsTitleLength);

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (PowerProfile profile in settings.Profiles)
            {
                if (string.IsNullOrWhiteSpace(profile.Id) || !ids.Add(profile.Id))
                {
                    profile.Id = PowerProfile.NewId();
                    ids.Add(profile.Id);
                }
                profile.Name = Bound(ProfileNames.Clean(profile.Name), MaxNameLength);
                profile.Color = ProfileColors.Normalize(profile.Color) ?? ProfileColors.Default;
                profile.Steps = (profile.Steps ?? []).Where(s => s != null).Take(MaxSteps).ToList();
                foreach (CommandStep step in profile.Steps)
                {
                    step.Command = Bound(step.Command, MaxCommandLength);
                    step.TimeoutSeconds = Math.Clamp(step.TimeoutSeconds, 1, CommandStep.MaxTimeoutSeconds);
                }
            }

            settings.Scripts = (settings.Scripts ?? []).Where(s => s != null).Take(MaxScripts).ToList();
            var scriptIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (StoredScript script in settings.Scripts)
            {
                if (string.IsNullOrWhiteSpace(script.Id) || !scriptIds.Add(script.Id))
                {
                    script.Id = PowerProfile.NewId();
                    scriptIds.Add(script.Id);
                }
                script.Name = ScriptNames.Clean(script.Name);
                script.Content = Bound(script.Content, StoredScript.MaxContentLength);
            }

            if (settings.Find(settings.ActiveProfileId) == null) settings.ActiveProfileId = null;
            foreach (PowerSource source in Enum.GetValues<PowerSource>())
            {
                if (settings.Find(settings.LinkedProfileId(source)) == null)
                    settings.SetLinkedProfileId(source, null);
            }
        }

        private static string Bound(string? text, int maxLength)
        {
            text ??= string.Empty;
            return text.Length > maxLength ? text[..maxLength] : text;
        }

        public static AppSettings Clone(AppSettings settings) =>
            JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, WriteOptions), ReadOptions)!;
    }

    public enum ReplaceOutcome
    {
        Saved,
        /// <summary>The settings changed since the proposal's revision: nothing was saved.</summary>
        Conflict,
        /// <summary>The client may not make this change: nothing was saved.</summary>
        Refused,
        /// <summary>The file could not be written, or is read-only.</summary>
        Failed,
    }

    public sealed record ReplaceResult(ReplaceOutcome Outcome, string? Problem);
}
