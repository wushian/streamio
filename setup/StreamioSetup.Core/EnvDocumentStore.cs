using System.ComponentModel;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;

namespace StreamioSetup.Core;

/// <summary>What the service program said about a configuration file. It never contains a setting value.</summary>
public sealed record ConfigCheckResult(int ExitCode, string Message)
{
    public bool IsValid => ExitCode == 0;
}

/// <summary>Validates and saves service.env files without losing their access rules.</summary>
public sealed partial class EnvDocumentStore(IProcessRunner processes, IFileSecurity security, ICurrentUser user)
{
    public EnvDocumentStore(SetupHost host) : this(host.Processes, host.FileSecurity, host.User) { }

    /// <summary>Start of the message when the content is in place but the owner or access rules changed.</summary>
    public const string SavedWithChangedAccess = "The settings were saved, but";

    /// <summary>Runs "exe --check-config" with STREAMIO_CONFIG_FILE set only for that process.</summary>
    public ConfigCheckResult Check(string exe, string path)
    {
        if (!File.Exists(exe)) throw new SetupException($"Missing {exe}");
        ProcessResult result;
        try
        {
            result = processes.Run(new ProcessRequest(exe, "--check-config")
            {
                Output = ProcessOutput.Capture,
                CaptureError = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                Encoding = Encoding.UTF8,
                Environment = new Dictionary<string, string?> { ["STREAMIO_CONFIG_FILE"] = path },
            });
        }
        catch (Win32Exception) { throw new SetupException($"Could not run {exe}"); }
        var message = AnsiColor().Replace(string.Join(' ', result.Lines), "");
        return new ConfigCheckResult(result.ExitCode, Whitespace().Replace(message, " ").Trim());
    }

    /// <summary>Checks the edited document. The candidate stays in the private data directory and never outlives this call.</summary>
    public ConfigCheckResult Test(EnvDocument document, string exe)
    {
        var candidate = document.Path + ".new";
        try
        {
            File.WriteAllBytes(candidate, document.ToBytes());
            return Check(exe, candidate);
        }
        finally { File.Delete(candidate); }
    }

    public void Save(EnvDocument document, string exe, bool allowIncomplete = false)
    {
        AssertUnchanged(document);
        var result = Test(document, exe);
        if (!result.IsValid && !allowIncomplete) throw new SetupException($"The settings were not saved. {result.Message}");
        var bytes = document.ToBytes();
        var candidate = document.Path + ".new";
        string access, owner;
        try
        {
            File.WriteAllBytes(candidate, bytes);
            AssertUnchanged(document);
            access = AccessText.From(security.ReadSddl(document.Path));
            owner = security.Read(document.Path).OwnerSid;
            // Replace keeps the access rules of the existing file, but not its owner or group.
            // Moving or copying over it keeps none of them.
            File.Replace(candidate, document.Path, null);
        }
        finally { File.Delete(candidate); }
        if (!File.ReadAllBytes(document.Path).AsSpan().SequenceEqual(bytes))
            throw new SetupException($"{document.Path} does not contain the saved settings. Reload it and check.");
        var newAccess = AccessText.From(security.ReadSddl(document.Path));
        var newOwner = security.Read(document.Path).OwnerSid;
        if (newAccess != access || !IsSafeOwner(owner, newOwner))
        {
            // Account identifiers and access rules only. No setting value belongs in this message.
            throw new SetupException($"{SavedWithChangedAccess} the owner or access rules of {document.Path} changed. " +
                $"Run install-service.cmd to restore them. Before: O:{owner} {access} After: O:{newOwner} {newAccess}");
        }
        document.Bytes = bytes;
    }

    /// <summary>The replacement belongs to whoever saves it, often Administrators instead of a user.</summary>
    public bool IsSafeOwner(string before, string after) => after == before || PathGuard.IsTrustedOwner(after, user.Sid);

    private static void AssertUnchanged(EnvDocument document)
    {
        if (!File.Exists(document.Path)) throw new SetupException($"Missing {document.Path}");
        if (!File.ReadAllBytes(document.Path).AsSpan().SequenceEqual(document.Bytes))
            throw new SetupException($"{document.Path} was changed by another program. Reload it and try again.");
    }

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    internal static partial Regex AnsiColor();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

public static class AccessText
{
    /// <summary>
    /// Only what decides access: the protected flag and the allow and deny rules in order.
    /// The primary group, the audit list and the inheritance markers grant nothing, and a replacement may change them.
    /// </summary>
    public static string From(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        if (descriptor.DiscretionaryAcl is not { } rules) return "D:NO_ACCESS_CONTROL";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            rule.AceFlags &= ~AceFlags.Inherited;
            var bytes = new byte[rule.BinaryLength];
            rule.GetBinaryForm(bytes, 0);
            // The first match decides, so a later copy of the same rule has no effect.
            if (seen.Add(Convert.ToBase64String(bytes))) rules[index] = rule;
            else rules.RemoveAce(index--);
        }
        descriptor.SetFlags(descriptor.ControlFlags &
            ~(ControlFlags.DiscretionaryAclAutoInheritRequired | ControlFlags.DiscretionaryAclAutoInherited));
        return descriptor.GetSddlForm(AccessControlSections.Access);
    }
}
