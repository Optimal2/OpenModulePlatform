using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace OpenModulePlatform.Bootstrapper.Tests;

// The forms are private and this project has no Windows Forms reference of its own, so the
// controls are reached by reflection.
public sealed class InstallerFormSelectionTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-bootstrapper-tests-" + Guid.NewGuid().ToString("N"));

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
    public void StateRefreshKeepsClearedSourceRefreshOption()
        => RunOnStaThread(() =>
        {
            var sourceRoot = Path.Join(_testRoot, "source");
            WriteFile(Path.Join(sourceRoot, "omp-components.json"), "{}");
            WriteFile(Path.Join(sourceRoot, "OpenModulePlatform.slnx"), "<Solution />");
            WriteFile(Path.Join(sourceRoot, "scripts", "deployment", "package-hostagent-first.ps1"), string.Empty);

            var configPath = Path.Join(_testRoot, "bootstrap.json");
            var config = new BootstrapConfig();
            config.DeveloperSource.SourceRoot = sourceRoot;
            // Without a service name the form does not look at the services of this computer.
            config.HostAgent.ServiceName = string.Empty;

            using var form = CreateForm(
                "InstallerForm",
                Array.Empty<BootstrapConfigProfile>(),
                config,
                configPath,
                Path.Join(_testRoot, "payload"),
                CliOptions.Parse(["--config", configPath]),
                false);
            var option = GetField(form, "_refreshPackageBeforePrimaryAction");

            Invoke(form, "RefreshInstallerState");
            Assert.True(GetProperty<bool>(option, "Checked"));

            SetProperty(option, "Checked", false);
            Invoke(form, "RefreshInstallerState");

            Assert.False(GetProperty<bool>(option, "Checked"));
        });

    [Fact]
    public void HostChangeSelectsNewObjectsAndKeepsClearedOnes()
        => RunOnStaThread(() =>
        {
            var payloadRoot = Path.Join(_testRoot, "payload");
            var definitions = Path.Join(payloadRoot, "data", "global", "module-definitions");
            WriteFile(Path.Join(definitions, "cleared.json"), "{}");
            WriteFile(Path.Join(definitions, "kept.json"), "{}");
            var hostA = CreateHostProfile("host-a");
            var hostB = CreateHostProfile("host-b");

            using var form = CreateForm(
                "UniversalPackageBuilderForm",
                payloadRoot,
                new[] { hostA, hostB },
                hostA.ConfigPath);
            // The item handler posts to the form, which requires a window handle.
            Assert.NotEqual(IntPtr.Zero, GetProperty<IntPtr>(form, "Handle"));
            var itemList = GetField(form, "_itemList");
            Assert.True(ReadSelection(itemList)["config-overlays/host-a/settings.json"]);

            var clearedIndex = ReadPackagePaths(itemList).IndexOf("module-definitions/cleared.json");
            Assert.True(clearedIndex >= 0);
            itemList.GetType().GetMethod("SetItemChecked")!.Invoke(itemList, [clearedIndex, false]);

            // Index 0 is the choice without a target host; the hosts follow in name order.
            SetProperty(GetField(form, "_hostBox"), "SelectedIndex", 2);

            var selection = ReadSelection(itemList);
            Assert.Equal(3, selection.Count);
            Assert.True(selection["config-overlays/host-b/settings.json"]);
            Assert.True(selection["module-definitions/kept.json"]);
            Assert.False(selection["module-definitions/cleared.json"]);
            Assert.Equal(
                "2 of 3 package object(s) selected",
                GetProperty<string>(GetField(form, "_itemSummaryLabel"), "Text"));
        });

    [Fact]
    public void HostSelectedAfterGlobalPackageGetsItsOwnObjects()
        => RunOnStaThread(() =>
        {
            var hostA = CreateHostProfile("host-a");
            var hostB = CreateHostProfile("host-b");

            using var form = CreateForm(
                "UniversalPackageBuilderForm",
                Path.Join(_testRoot, "payload"),
                new[] { hostA, hostB },
                hostA.ConfigPath);
            // The item handler posts to the form, which requires a window handle.
            Assert.NotEqual(IntPtr.Zero, GetProperty<IntPtr>(form, "Handle"));
            var hostBox = GetField(form, "_hostBox");
            var itemList = GetField(form, "_itemList");

            SetProperty(hostBox, "SelectedIndex", 0);
            Assert.Empty(ReadSelection(itemList));

            SetProperty(hostBox, "SelectedIndex", 2);
            var selected = Assert.Single(ReadSelection(itemList));
            Assert.Equal("config-overlays/host-b/settings.json", selected.Key);
            Assert.True(selected.Value);
        });

    private BootstrapConfigProfile CreateHostProfile(string hostKey)
    {
        var profileRoot = Path.Join(_testRoot, "hosts", hostKey);
        WriteFile(Path.Join(profileRoot, "config-overlays", "settings.json"), "{}");
        return new BootstrapConfigProfile(hostKey, Path.Join(profileRoot, "bootstrap.json"), []);
    }

    private static Dictionary<string, bool> ReadSelection(object itemList)
    {
        var getItemChecked = itemList.GetType().GetMethod("GetItemChecked")!;
        return ReadPackagePaths(itemList)
            .Select((path, index) => (Path: path, Checked: (bool)getItemChecked.Invoke(itemList, [index])!))
            .ToDictionary(static item => item.Path, static item => item.Checked, StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> ReadPackagePaths(object itemList)
    {
        // CheckedListBox hides the property of its base class, so only its own is looked up.
        var items = itemList.GetType()
            .GetProperty("Items", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .GetValue(itemList);
        return Assert.IsAssignableFrom<IEnumerable>(items)
            .Cast<object>()
            .Select(static item => GetProperty<Program.UniversalPackageCandidate>(item, "Candidate").PackagePath)
            .ToList();
    }

    private static IDisposable CreateForm(string typeName, params object[] arguments)
    {
        var type = typeof(Program).GetNestedType(typeName, BindingFlags.NonPublic);
        Assert.NotNull(type);
        return Assert.IsAssignableFrom<IDisposable>(Activator.CreateInstance(type, arguments));
    }

    private static object GetField(object instance, string name)
    {
        var value = instance.GetType().GetField(name, PrivateInstance)?.GetValue(instance);
        Assert.NotNull(value);
        return value;
    }

    private static T GetProperty<T>(object instance, string name)
        => Assert.IsType<T>(instance.GetType().GetProperty(name)?.GetValue(instance));

    private static void SetProperty(object instance, string name, object value)
    {
        var property = instance.GetType().GetProperty(name);
        Assert.NotNull(property);
        property.SetValue(instance, value);
    }

    private static void Invoke(object instance, string name)
    {
        var method = instance.GetType().GetMethod(name, PrivateInstance);
        Assert.NotNull(method);
        method.Invoke(instance, null);
    }

    // Windows Forms requires an STA thread and installs a synchronization context on it, so the
    // test uses a thread of its own instead of one that the test runner uses again.
    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
