using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PcPowerTools.Core
{
    /// <summary>
    /// Whether only administrators can change a file or folder: the test every file an
    /// elevated command uses must pass. Someone without administrator rights who could rewrite
    /// a program, a script or a configuration an elevated command uses, or swap it, or put a
    /// DLL beside the program, could make that command run what they like, with administrator
    /// rights.
    ///
    /// For the path itself and every folder above it, up to the drive, the owner and each
    /// allow entry of the access list are read. Only SYSTEM, Administrators and service
    /// accounts (TrustedInstaller among them) count as trusted; any other owner fails it (an
    /// owner may change the permissions, and chose what is in it), and so does any other
    /// account or group allowed a right that changes what the path holds, or an allow entry of
    /// a kind the check does not know:
    /// <list type="bullet">
    /// <item>the path: writing it, deleting it, changing its permissions or its owner;</item>
    /// <item>the folder holding it: those, or adding files or folders to it, or deleting what it holds;</item>
    /// <item>every folder above: deleting it or what it holds, changing its permissions or owner
    /// (a folder can be swapped for another only by renaming it). Creating folders there is
    /// fine: the drive's root allows that to every user.</item>
    /// </list>
    /// Links are followed: the folders of the final path are checked as well as those of the
    /// path as given. Deny entries are ignored, so a path is never passed by mistake, only
    /// failed. A path on the network, or whose permissions cannot be read, fails.
    /// </summary>
    public static partial class ProtectedPaths
    {
        private const int WriteData = 0x2;        // FILE_WRITE_DATA, FILE_ADD_FILE
        private const int AppendData = 0x4;       // FILE_APPEND_DATA, FILE_ADD_SUBDIRECTORY
        private const int DeleteChild = 0x40;     // FILE_DELETE_CHILD
        private const int Delete = 0x10000;
        private const int WriteDac = 0x40000;
        private const int WriteOwner = 0x80000;
        private const int GenericAll = 0x10000000;
        private const int GenericWrite = 0x40000000;

        internal const int TargetRights = WriteData | AppendData | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;
        internal const int HolderRights = WriteData | AppendData | DeleteChild | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;
        private const int AncestorRights = DeleteChild | Delete | WriteDac | WriteOwner | GenericAll;

        private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

        /// <summary>
        /// Null when only administrators can change <paramref name="path"/> (a file or a folder)
        /// or what it holds, otherwise why not. A path that does not exist passes only if only
        /// administrators could create it: its nearest existing folder must pass as a holder.
        /// </summary>
        public static string? Check(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "no path";
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return $"{path} is not a valid path";
            }
            if (IsNetworkPath(full)) return $"{full} is on the network";

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                string? holder = Path.GetDirectoryName(full);
                while (holder != null && !Directory.Exists(holder)) holder = Path.GetDirectoryName(holder);
                return holder == null ? $"{full} does not exist" : CheckChain(holder, asHolder: true);
            }

            string? problem = CheckChain(full, asHolder: false);
            if (problem != null) return problem;
            string? final = FinalPath(full);
            if (final == null) return $"{full} cannot be checked: its final path cannot be read";
            if (IsNetworkPath(final)) return $"{full} leads to {final}, which is on the network";
            return string.Equals(final.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? null
                : CheckChain(final, asHolder: false);
        }

        /// <summary>Null when only administrators can add files to <paramref name="folder"/> (a folder of PATH, say), otherwise why not.</summary>
        public static string? CheckFolder(string folder)
        {
            if (!Directory.Exists(folder)) return $"{folder} does not exist";
            string? problem = CheckChain(Path.GetFullPath(folder), asHolder: true);
            if (problem != null) return problem;
            string? final = FinalPath(folder);
            if (final == null) return $"{folder} cannot be checked: its final path cannot be read";
            return string.Equals(final.TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? null
                : CheckChain(final, asHolder: true);
        }

        internal static bool IsNetworkPath(string path) =>
            path.StartsWith(@"\\", StringComparison.Ordinal) &&
            !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal);

        /// <summary>Checks <paramref name="path"/> (as the target, or as the folder holding one) and every folder above it.</summary>
        private static string? CheckChain(string path, bool asHolder)
        {
            string? current = path;
            int rights = asHolder ? HolderRights : TargetRights;
            bool first = true;
            while (current != null)
            {
                bool isFile = first && !asHolder && File.Exists(current);
                string? problem = CheckOne(current, isFile, rights);
                if (problem != null) return problem;

                string? parent = Path.GetDirectoryName(current);
                // The folder holding the target may not take new files either (a DLL beside a program).
                rights = first && !asHolder ? HolderRights : AncestorRights;
                first = false;
                current = parent;
            }
            return null;
        }

        private static string? CheckOne(string path, bool isFile, int forbidden)
        {
            string? problem = CheckAccess(path, isFile, forbidden, out SecurityIdentifier? owner);
            if (problem != null) return problem;
            // An owner may always change the permissions (an OWNER RIGHTS entry can say otherwise,
            // but the owner may have written the contents before it was there): only trusted owners pass.
            return owner == null || IsTrusted(owner) ? null : $"{path} is owned by {Describe(owner)}";
        }

        /// <summary>
        /// Null when no one but SYSTEM, Administrators and services is allowed any of
        /// <paramref name="forbidden"/> on <paramref name="path"/>; <paramref name="owner"/> is its
        /// owner, which this does not judge. The raw access list is read, so an allow entry of a
        /// kind this does not know (a conditional one, say) fails rather than being skipped.
        /// </summary>
        internal static string? CheckAccess(string path, bool isFile, int forbidden, out SecurityIdentifier? owner)
        {
            owner = null;
            RawSecurityDescriptor descriptor;
            try
            {
                FileSystemSecurity security = isFile
                    ? new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                    : new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException
                                           or PrivilegeNotHeldException or SystemException)
            {
                return $"the permissions of {path} cannot be read ({ex.Message})";
            }

            owner = descriptor.Owner;
            if (descriptor.DiscretionaryAcl == null) return $"{path} has no permissions at all, so anyone can change it";

            foreach (GenericAce ace in descriptor.DiscretionaryAcl)
            {
                if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue; // applies only to what it holds
                if (ace is not KnownAce known)
                {
                    if (ace.AceType is AceType.AccessDenied or AceType.AccessDeniedObject or AceType.AccessDeniedCallback
                        or AceType.AccessDeniedCallbackObject) continue;
                    return $"{path} has a permission entry that cannot be checked";
                }
                bool allows = ace.AceType is AceType.AccessAllowed or AceType.AccessAllowedCallback or AceType.AccessAllowedObject
                    or AceType.AccessAllowedCallbackObject or AceType.AccessAllowedCompound;
                if (!allows) continue;
                SecurityIdentifier sid = known.SecurityIdentifier;
                if (IsTrusted(sid) || sid == CreatorOwner) continue;
                if ((known.AccessMask & forbidden) != 0)
                    return sid == OwnerRights && owner != null ? $"{Describe(owner)} (the owner) can change {path}" : $"{Describe(sid)} can change {path}";
            }
            return null;
        }

        /// <summary>SYSTEM, Administrators, and services (NT SERVICE\..., TrustedInstaller included).</summary>
        internal static bool IsTrusted(SecurityIdentifier sid) =>
            sid == LocalSystem || sid == Administrators || sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal);

        // CREATOR OWNER only says what a new object's owner gets (an entry of its own then);
        // OWNER RIGHTS is what the owner gets, instead of being able to change the permissions.
        // Internal: DataFolderGuard grants it, and asks for the rights masks.
        private static readonly SecurityIdentifier CreatorOwner = new("S-1-3-0");
        internal static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");

        private static string Describe(SecurityIdentifier sid)
        {
            try
            {
                return sid.Translate(typeof(NTAccount)).Value;
            }
            catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
            {
                return sid.Value;
            }
        }

        /// <summary>The path with every link and junction resolved; null when it cannot be opened.</summary>
        internal static string? FinalPath(string path)
        {
            using SafeFileHandle handle = CreateFileW(path, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            var buffer = new char[1024];
            uint length;
            unsafe
            {
                fixed (char* chars = buffer) length = GetFinalPathNameByHandleW(handle, chars, (uint)buffer.Length, 0);
            }
            if (length == 0 || length >= buffer.Length) return null;
            string final = new(buffer, 0, (int)length);
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + final[8..];
            return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
        }

        private const uint FileReadAttributes = 0x80;
        private const uint FileShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition,
            uint flags, IntPtr template);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);
    }
}
