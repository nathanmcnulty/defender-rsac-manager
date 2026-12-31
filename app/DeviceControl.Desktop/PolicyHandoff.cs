using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class PolicyHandoff(PolicyExport publisher)
{
    internal const string ManifestName = "manifest.json";
    internal const string ReportName = "Review.md";
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal string Publish(string selectedParent, ProjectPolicy policy, PolicyEditorService editor,
        PolicyComparison? comparison = null, string? baselineDigest = null)
    {
        if (editor.Report.Format is not { } format || (comparison is null) != (baselineDigest is null))
            throw new InvalidOperationException("Select a validated policy and a complete comparison when using a baseline.");

        var payloads = editor.Export(format);
        var revision = OfflinePolicies.PolicyDigest(policy);
        var files = payloads.Append(new PolicyFile(ReportName, Review(editor.Report, revision, comparison, baselineDigest, editor.UsesLegacyWindowsGroupsRoot))).ToArray();
        var manifest = new Manifest(1, CurrentVersion(), editor.Platform.ToString(), format.ToString(), revision,
            baselineDigest, files.Select(file => new ManifestFile(file.Name, Hash(Encoding.UTF8.GetBytes(file.Text)))).ToArray());
        var manifestText = JsonSerializer.Serialize(manifest, ManifestOptions) + Environment.NewLine;

        var folderName = $"Policy-handoff-{Guid.NewGuid():N}";
        var path = Path.Combine(Path.GetFullPath(selectedParent), folderName);
        var folder = ExportDestinationPath.Resolve(path);
        var parent = Path.GetDirectoryName(folder)!;
        var parentId = ExportFileIdentity.Read(parent, directory: true);
        ExportDirectory.CreateExclusive(folder);
        try
        {
            if (ExportDestinationPath.Resolve(path) != folder || ExportFileIdentity.Read(parent, directory: true) != parentId)
                throw new IOException("The selected parent folder changed during handoff creation.");

            var folderId = ExportFileIdentity.Read(folder, directory: true);
            var destinations = new List<PolicyExport.Destination>();
            try
            {
                foreach (var file in files)
                    destinations.Add(Capture(file.Name, file.Text));
                publisher.Publish(destinations);

                for (var index = 0; index < destinations.Count; index++)
                    Verify(destinations[index], manifest.Files[index].Sha256);

                using var marker = Capture(ManifestName, manifestText);
                publisher.Publish([marker]);
                Verify(marker, Hash(Encoding.UTF8.GetBytes(manifestText)));
            }
            finally
            {
                foreach (var destination in destinations)
                    destination.Dispose();
            }

            PolicyExport.Destination Capture(string name, string contents)
            {
                var destination = PolicyExport.Destination.Capture(Path.Combine(path, name), contents);
                if (folderId is not null && destination.Directory == folderId && destination.File is null &&
                    destination.Path == Path.Combine(folder, name))
                    return destination;
                destination.Dispose();
                throw new IOException($"The fresh handoff destination changed for '{name}'.");
            }
        }
        catch (Exception error)
        {
            throw new IOException($"Handoff could not be verified at '{folder}'. Inspect the output before sharing. {error.Message}", error);
        }

        return folder;
    }

    private static void Verify(PolicyExport.Destination destination, string expected)
    {
        using var pin = ExportFileIdentity.Pin(destination.Path, readContents: true)
            ?? throw new IOException($"Handoff file disappeared: '{destination.SelectedPath}'.");
        destination.Revalidate(pin.Identity);
        using var stream = pin.OpenRead();
        if (!expected.Equals(Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Checksum verification failed for '{destination.SelectedPath}'.");
        destination.Revalidate(pin.Identity);
    }

    private static string CurrentVersion()
    {
        var assembly = typeof(PolicyHandoff).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
            assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Review(PolicyReport report, string revision, PolicyComparison? comparison, string? baselineDigest,
        bool usesLegacyGroupsRoot)
    {
        var lines = new List<string>
        {
            "# Device Control policy handoff",
            "",
            $"- Platform and format: {report.Platform} · {report.Format}",
            $"- Policy revision: `{revision}`",
            $"- Configured policy: {report.Groups} group(s) and {report.Rules} rule(s)",
            "- Offline checks passed. Native parsing and endpoint behavior still require validation."
        };

        if (report.MacDefaultEnforcement is { } configured)
            lines.Add($"- macOS default enforcement: {configured}.");
        if (report.MacFeatureSettings.Count > 0)
            lines.Add($"- Configured macOS features: {string.Join(", ", report.MacFeatureSettings.Select(field => $"{field.Label}: {field.Value}"))}.");

        if (usesLegacyGroupsRoot)
            lines.Add("- Groups.xml uses the legacy Groups root. Microsoft documents PolicyGroups for Group Policy. Check parser compatibility on your target Defender build.");

        if (report.SourceReviewNote is { } sourceReviewNote)
            lines.Add($"- {sourceReviewNote}");

        lines.AddRange(["", "## Comparison", ""]);
        if (baselineDigest is not null)
        {
            lines.Add($"Baseline revision: `{baselineDigest}`.");
            lines.Add("");
        }
        if (comparison is null)
            lines.Add("No baseline was selected for this handoff.");
        else if (!comparison.FilesDiffer)
            lines.Add("Exported policy files match the selected baseline.");
        else
        {
            if (comparison.DefaultEnforcementChange is { } defaultChange)
                lines.Add($"- Default enforcement: {defaultChange.Before} → {defaultChange.After}.");
            foreach (var feature in comparison.MacFeatureChanges)
                lines.Add($"- {feature.Label}: {feature.Before} → {feature.After}.");
            foreach (var change in comparison.Changes)
            {
                lines.Add($"- {change.Kind} {change.Item.Kind} `{Guid.Parse(change.Item.Id):D}`");
                if (change.Before is not { } before || change.After is not { } after)
                    continue;
                var firstDetail = lines.Count;
                if (before.Item.Name != after.Item.Name)
                    lines.Add("  - Name changed.");
                AddReferenceChange(lines, "Included", before.Include, after.Include);
                AddReferenceChange(lines, "Excluded", before.Exclude, after.Exclude);
                if (!before.Inspection.SequenceEqual(after.Inspection))
                    lines.Add("  - Configured details changed.");
                if (lines.Count == firstDetail)
                    lines.Add("  - Source changed outside the inspected fields.");
            }
            if (comparison.OrderChanged)
                lines.Add("- The order of existing groups or rules changed.");
            if (comparison.Changes.Count == 0)
                lines.Add("- Exported files differ outside the group and rule summaries.");
            lines.Add("");
            lines.Add("Review the complete policy files for detailed changes and additional conditions.");
        }

        lines.AddRange(["", "## Verify before applying", "",
            "1. Check each file against its SHA-256 in `manifest.json`. The manifest identifies the reviewed file set.",
            "2. Validate the policy format on the target platform.",
            "",
            NativeChecks(report.Format!.Value),
            "",
            "3. On an isolated test endpoint, confirm policy delivery and observe representative allowed and denied operations.",
            "",
            "The report omits project inventory, Hunting results, and project labels. Policy files contain their original identifiers and values."]);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static void AddReferenceChange(List<string> lines, string kind, string? before, string? after)
    {
        if (before == after)
            return;
        if (before is null || after is null)
        {
            lines.Add($"  - {kind} group reference structure changed. Review the policy source.");
            return;
        }

        var beforeIds = PolicyEditorService.ParseGroupReferences(before).Select(Guid.Parse).ToArray();
        var afterIds = PolicyEditorService.ParseGroupReferences(after).Select(Guid.Parse).ToArray();
        var afterCounts = afterIds.CountBy(id => id).ToDictionary();
        var retained = beforeIds.CountBy(id => id)
            .Sum(pair => Math.Min(pair.Value, afterCounts.GetValueOrDefault(pair.Key)));
        var added = afterIds.Length - retained;
        var removed = beforeIds.Length - retained;
        if (added != 0 || removed != 0)
            lines.Add($"  - {kind} group references changed ({added} added, {removed} removed).");
        else if (!beforeIds.SequenceEqual(afterIds))
            lines.Add($"  - {kind} group reference order changed.");
        else
            lines.Add($"  - {kind} group reference spelling changed.");
    }

    private static string NativeChecks(PolicyFileFormat format) => format switch
    {
        PolicyFileFormat.WindowsXmlPair =>
            """
                - From an elevated prompt on a Defender test endpoint, run the installed platform's `MpCmdRun.exe -DeviceControl -TestPolicyXml "Groups.xml" -Groups` and `MpCmdRun.exe -DeviceControl -TestPolicyXml "PolicyRules.xml" -Rules`. Use the full paths to these files.
                - [Microsoft's Windows validation instructions](https://learn.microsoft.com/en-us/defender-endpoint/device-control-configure#validate-device-control-xml-files-with-mpcmdrun)
            """,
        PolicyFileFormat.MacJson =>
            """
                - On a test Mac with Defender installed, run `mdatp device-control policy validate --path DeviceControl.json`.
                - [Microsoft's macOS validation instructions](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual#create-and-validate-the-device-control-policy)
            """,
        PolicyFileFormat.MacMobileConfig =>
            """
                - Run `plutil -lint DeviceControl.mobileconfig` to check the property list. Validate the profile's embedded Device Control JSON using Defender's `mdatp device-control policy validate --path` on an extracted JSON file.
                - [Microsoft's macOS validation instructions](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual#create-and-validate-the-device-control-policy)
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private sealed record Manifest(int Schema, string AppVersion, string Platform, string Format, string PolicyRevision,
        string? BaselineRevision, ManifestFile[] Files);

    private sealed record ManifestFile(string Name, string Sha256);
}
