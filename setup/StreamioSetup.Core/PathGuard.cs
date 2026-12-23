using System.Security.AccessControl;

namespace StreamioSetup.Core;

/// <summary>Refuses locations that an ordinary user could change under an elevated or LocalSystem process.</summary>
public sealed class PathGuard(IFileSecurity security, ICurrentUser user)
{
    private const FileSystemRights WriteRights = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    // Everyone, Interactive, Authenticated Users and Users.
    private static readonly string[] UntrustedSids = ["S-1-1-0", "S-1-5-4", "S-1-5-11", "S-1-5-32-545"];

    public static bool IsTrustedOwner(string sid, string currentUserSid) =>
        sid is "S-1-5-18" or "S-1-5-32-544" || sid == currentUserSid;

    public void AssertPrivate(string path) => Check(path, newDirectory: false);

    /// <summary>Restricts access after checking the path. A new directory may still have inherited user rights.</summary>
    public void Restrict(string path, string? account = null, FileSystemRights rights = default, bool newDirectory = false)
    {
        Check(path, newDirectory);
        security.Restrict(path, account, rights);
    }

    private void Check(string path, bool newDirectory)
    {
        if (!Path.Exists(path)) throw new SetupException($"Cannot find path '{path}' because it does not exist.");
        var current = security.Read(path);
        if (current.IsLink) throw new SetupException($"Refusing link at {path}");
        if (!IsTrustedOwner(current.OwnerSid, user.Sid))
            throw new SetupException($"Expected an administrator-owned location at {path}");
        if (newDirectory) return;
        // A LocalSystem service must never start from a user-writable location.
        if (current.Entries.Any(entry => entry.Allow && UntrustedSids.Contains(entry.Sid) && (entry.Rights & WriteRights) != 0))
            throw new SetupException($"Untrusted users have write access to {path}. Use a dedicated administrator-owned directory.");
    }
}
