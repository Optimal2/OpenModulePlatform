using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// A HostAgent backup holds a copy of the credential store, which any account that can read
/// the file can decrypt, so the ACL of the backup is asserted here and not only its content.
/// </summary>
[Collection(InstallOutputTestCollection.Name)]
public sealed class HostAgentBackupAclTests : IDisposable
{
    private const string StoreFileName = "hostagent.credentials.json";

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-hostagent-backup-tests-" + Guid.NewGuid().ToString("N"));

    private readonly string _installPath;

    public HostAgentBackupAclTests()
    {
        // A folder below C:\ lets local users read what is created in it; a folder below the
        // user's temp directory does not, so that inherited rule is added here.
        var root = Directory.CreateDirectory(_testRoot);
        var security = root.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        root.SetAccessControl(security);

        _installPath = Path.Join(_testRoot, "Services", "HostAgent");
        WriteInstall(_installPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, recursive: true);
            }
        }
        catch (IOException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    [Fact]
    public void BackupIsReadableOnlyByAdministratorsSystemAndTheInstaller()
    {
        var backupPath = InstallationEngine.BackupHostAgentInstall(_installPath);

        Assert.Equal("{}", File.ReadAllText(Path.Join(backupPath, StoreFileName)));
        AssertRestricted(backupPath);
    }

    [Fact]
    public void EarlierBackupIsRestricted()
    {
        var earlierBackup = Path.Join(_testRoot, "ServicesBackups", "HostAgent-20260101-000000Z");
        WriteInstall(earlierBackup);
        var unrelated = Path.Join(_testRoot, "ServicesBackups", "Other");
        Directory.CreateDirectory(unrelated);

        InstallationEngine.RestrictEarlierHostAgentBackups(_installPath);

        AssertRestricted(earlierBackup);
        Assert.False(new DirectoryInfo(unrelated)
            .GetAccessControl(AccessControlSections.Access)
            .AreAccessRulesProtected);
    }

    [Fact]
    public void MissingBackupFolderIsNotCreated()
    {
        InstallationEngine.RestrictEarlierHostAgentBackups(_installPath);

        Assert.False(Directory.Exists(Path.Join(_testRoot, "ServicesBackups")));
    }

    private static void WriteInstall(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(
            Path.Join(path, InstallationEngine.HostAgentWindowsServiceExecutableName),
            "binary");
        File.WriteAllText(Path.Join(path, StoreFileName), "{}");
    }

    private static void AssertRestricted(string backupPath)
    {
        Assert.True(new DirectoryInfo(backupPath)
            .GetAccessControl(AccessControlSections.Access)
            .AreAccessRulesProtected);

        var expected = new HashSet<SecurityIdentifier>
        {
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new(WellKnownSidType.LocalSystemSid, null)
        };
        using (var current = WindowsIdentity.GetCurrent())
        {
            expected.Add(current.User!);
        }

        var actual = new FileInfo(Path.Join(backupPath, StoreFileName))
            .GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(static rule => (SecurityIdentifier)rule.IdentityReference)
            .ToHashSet();
        Assert.Equal(expected, actual);
    }
}
