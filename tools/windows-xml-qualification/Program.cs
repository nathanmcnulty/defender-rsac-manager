using DeviceControl.Formats.Windows;

const string groups = """
    <Groups>
      <Group Id="{add35867-5550-46b7-8804-4b285908e340}" Type="Device">
        <Name>Synthetic removable media</Name>
        <MatchType>MatchAny</MatchType>
        <DescriptorIdList>
          <PrimaryId>RemovableMediaDevices</PrimaryId>
        </DescriptorIdList>
      </Group>
    </Groups>
    """;
const string rules = """
    <PolicyRules>
      <PolicyRule Id="{2b6ab6e0-0550-4d75-946c-f1a9ad3c4673}">
        <Name>Synthetic removable media read</Name>
        <IncludedIdList>
          <GroupId>{add35867-5550-46b7-8804-4b285908e340}</GroupId>
        </IncludedIdList>
        <ExcludedIdList />
        <Entry Id="{300cb15c-1158-4b97-a90c-a6d95f652bbc}">
          <Type>Allow</Type>
          <Options>0</Options>
          <AccessMask>1</AccessMask>
        </Entry>
      </PolicyRule>
    </PolicyRules>
    """;

var directory = Directory.CreateDirectory(args.Single()).FullName;
var legacy = WindowsPolicy.Import(groups, rules);
WritePair(legacy, directory);
var modernRoot = legacy.Edit((document, _) => document.Root!.Name = "PolicyGroups");
WritePair(modernRoot, Directory.CreateDirectory(Path.Combine(directory, "modern-root")).FullName);
WritePair(WindowsPolicy.CreateRemovableMediaWriteBlock(),
    Directory.CreateDirectory(Path.Combine(directory, "starter")).FullName);

static void WritePair(WindowsPolicy policy, string directory)
{
    var exported = policy.Export();
    File.WriteAllText(Path.Combine(directory, "Groups.xml"), exported.GroupsXml);
    File.WriteAllText(Path.Combine(directory, "PolicyRules.xml"), exported.RulesXml);
}
