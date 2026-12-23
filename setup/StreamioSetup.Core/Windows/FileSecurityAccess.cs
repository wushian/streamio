using System.Security.AccessControl;
using System.Security.Principal;

namespace StreamioSetup.Core.Windows;

internal sealed class FileSecurityAccess : IFileSecurity
{
    public PathSecurity Read(string path)
    {
        var security = Get(path);
        var entries = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => new AccessEntry(rule.AccessControlType == AccessControlType.Allow, rule.IdentityReference.Value, rule.FileSystemRights))
            .ToList();
        var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value ?? "";
        return new PathSecurity(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), owner, entries);
    }

    public string ReadSddl(string path) => Get(path).GetSecurityDescriptorSddlForm(
        AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);

    private static FileSystemSecurity Get(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();

    public void Restrict(string path, string? account, FileSystemRights rights)
    {
        var security = Get(path);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            security.RemoveAccessRuleSpecific(rule);
        var inherit = security is DirectorySecurity ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        foreach (var sid in new[] { "S-1-5-18", "S-1-5-32-544" }) Allow(new SecurityIdentifier(sid), FileSystemRights.FullControl);
        if (account is not null) Allow(new NTAccount(account), rights);
        if (security is DirectorySecurity directory) new DirectoryInfo(path).SetAccessControl(directory);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);

        void Allow(IdentityReference identity, FileSystemRights access) => security.AddAccessRule(
            new FileSystemAccessRule(identity, access, inherit, PropagationFlags.None, AccessControlType.Allow));
    }
}
