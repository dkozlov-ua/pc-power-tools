using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The installed service's data folder, %ProgramData%\PcPowerTools: settings.json, the scripts
    /// folder, a TEMP for elevated commands and the service's log. Everything in it decides what
    /// runs with administrator rights, so only SYSTEM and Administrators may change it: it is
    /// created owned by Administrators, with a protected access list (nothing inherited from
    /// ProgramData, where any user may create folders) that lets users read it and its log but
    /// not its temp folder. What an elevated process of the user's leaves here (the administrator
    /// window's log) is owned by the user, and an owner may change the permissions of what
    /// they own; an inherited OWNER RIGHTS entry takes that away, leaving the owner only
    /// reading, and the next start hands such files to Administrators.
    ///
    /// ProgramData lets any user create a folder, so one by this name may be waiting before
    /// the service first runs, with files, links or permissions of someone else's choosing.
    /// At every start the folder and everything in it are checked (<see cref="ProtectedPaths"/>,
    /// and no links anywhere); a folder that fails is moved aside, untouched, and a new one is
    /// created.
    /// </summary>
    public static class DataFolderGuard
    {
        public const string ScriptsFolderName = "scripts";
        public const string TempFolderName = "temp";

        private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier AuthenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);

        /// <summary>Makes <paramref name="root"/> a protected data folder, as described above. Throws when it cannot.</summary>
        public static void Prepare(string root)
        {
            string full = Path.GetFullPath(root);
            if (Directory.Exists(full) || File.Exists(full))
            {
                string? problem = Problem(full, fixOwners: true);
                if (problem == null)
                {
                    EnsureChildren(full);
                    return;
                }
                string aside = full + $".untrusted-{DateTime.Now:yyyyMMdd-HHmmss}";
                Log.Error($"DataFolderGuard: {full} is not safe ({problem}); it is moved to {aside} and a new one is made.");
                if (Directory.Exists(full)) Directory.Move(full, aside);
                else File.Move(full, aside);
            }
            new DirectoryInfo(full).Create(Security(usersRead: true));
            // Someone may have made the folder again between the move and the create, which then
            // leaves theirs in place: check what is there now, whoever made it.
            if (Problem(full, fixOwners: false) is { } after)
                throw new InvalidOperationException($"{full} is not safe right after it was made ({after}).");
            EnsureChildren(full);
            Log.Info($"DataFolderGuard: created {full}.");
        }

        /// <summary>Null when <paramref name="root"/> and all it holds can be changed only by administrators; otherwise why not.</summary>
        public static string? Problem(string root) => Problem(root, fixOwners: false);

        /// <summary>
        /// The root itself must pass <see cref="ProtectedPaths"/> outright, owner included: only an
        /// administrator can have made it so. What it holds must have no links and no permission
        /// for anyone else; an owner that is not an administrator is only possible for what an
        /// elevated process left there (the administrator window, or an elevated command run in
        /// console mode), and with
        /// <paramref name="fixOwners"/> it is handed to Administrators.
        /// </summary>
        private static string? Problem(string root, bool fixOwners)
        {
            if (!Directory.Exists(root)) return $"{root} is not a folder";
            if (IsLink(root)) return $"{root} is a link";
            if (ProtectedPaths.CheckFolder(root) is { } problem) return problem;
            foreach (string entry in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         AttributesToSkip = 0,
                         IgnoreInaccessible = false,
                     }))
            {
                if (IsLink(entry)) return $"{entry} is a link";
                bool isFile = File.Exists(entry);
                int rights = isFile ? ProtectedPaths.TargetRights : ProtectedPaths.HolderRights;
                if (ProtectedPaths.CheckAccess(entry, isFile, rights, out SecurityIdentifier? owner) is { } inner) return inner;
                if (owner == null || ProtectedPaths.IsTrusted(owner)) continue;
                if (!fixOwners) return $"{entry} is owned by {owner}";
                SetOwner(entry, isFile);
                Log.Info($"DataFolderGuard: {entry} was owned by {owner}; it is the Administrators' now.");
            }
            return null;
        }

        private static void SetOwner(string path, bool isFile)
        {
            if (isFile)
            {
                var file = new FileInfo(path);
                FileSecurity security = file.GetAccessControl(AccessControlSections.Owner);
                security.SetOwner(Administrators);
                file.SetAccessControl(security);
            }
            else
            {
                var folder = new DirectoryInfo(path);
                DirectorySecurity security = folder.GetAccessControl(AccessControlSections.Owner);
                security.SetOwner(Administrators);
                folder.SetAccessControl(security);
            }
        }

        /// <summary>The scripts folder (inheriting the root's permissions) and the temp folder (administrators only).</summary>
        private static void EnsureChildren(string root)
        {
            var scripts = new DirectoryInfo(Path.Combine(root, ScriptsFolderName));
            if (!scripts.Exists)
            {
                scripts.Create();
                SetOwner(scripts.FullName, isFile: false); // whoever made it, the Administrators' (its permissions inherit)
            }
            var temp = new DirectoryInfo(Path.Combine(root, TempFolderName));
            if (!temp.Exists) temp.Create(Security(usersRead: false));
        }

        private static DirectorySecurity Security(bool usersRead)
        {
            var security = new DirectorySecurity();
            security.SetOwner(Administrators);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, everything,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, everything,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(ProtectedPaths.OwnerRights, FileSystemRights.ReadAndExecute, everything,
                PropagationFlags.None, AccessControlType.Allow));
            if (usersRead)
            {
                security.AddAccessRule(new FileSystemAccessRule(AuthenticatedUsers, FileSystemRights.ReadAndExecute, everything,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            return security;
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
