using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal static class SampleProject
{
    internal const string Name = "Offline sample";
    // These IDs identify the practice groups even after the sample is renamed or reopened.
    private static readonly Guid WindowsGroupId = new("88888888-8888-4888-8888-888888888881");
    private static readonly Guid MacGroupId = new("88888888-8888-4888-8888-888888888882");

    internal static Project Create()
    {
        var device = new Peripheral(Guid.NewGuid(), "Practice drive", "4321", "DCBA", "DEMO-DRIVE");
        var windows = new ProjectPolicy(Guid.NewGuid(), "Sample Windows policy", Platform.Windows,
            nameof(PolicyFileFormat.WindowsXmlPair), Read("preview-groups.xml"), Read("preview-rules.xml"));
        var mac = new ProjectPolicy(Guid.NewGuid(), "Sample macOS policy", Platform.MacOS,
            nameof(PolicyFileFormat.MacJson), Read("preview-policy-macos.json"), null);
        OfflinePolicies.Read(windows);
        OfflinePolicies.Read(mac);
        return Project.Create(Name) with
        {
            Inventory = [device],
            Groups =
            [
                new(WindowsGroupId, "Windows practice group", Platform.Windows, [device.Id]),
                new(MacGroupId, "macOS practice group", Platform.MacOS, [device.Id])
            ],
            Policies = [windows, mac]
        };
    }

    internal static bool IsPracticeGroup(PeripheralGroup? group) =>
        group is not null && group.Id == (group.Platform == Platform.Windows ? WindowsGroupId : MacGroupId);

    internal static (string Source, string Text) ReadInventory() =>
        ("Built-in practice CSV", Read("preview-inventory.csv"));

    private static string Read(string name)
    {
        using var stream = typeof(SampleProject).Assembly.GetManifestResourceStream($"OfflineSamples.{name}")
            ?? throw new InvalidOperationException($"The sample file {name} is unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
