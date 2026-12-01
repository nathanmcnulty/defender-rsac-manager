using DeviceControl.Formats.MacOS;

var fixtureDirectory = args[0];
var outputDirectory = Directory.CreateDirectory(args[1]).FullName;

var policy = MacPolicy.Import(File.ReadAllText(Path.Combine(fixtureDirectory, "deny_removable_media_except_kingston.json")));
var created = MacMobileConfig.Create(policy, "org.example.device-control", "Synthetic Device Control & DLP");
var edited = MacMobileConfig.Import(File.ReadAllText(Path.Combine(fixtureDirectory, "demo.mobileconfig")))
    .EditPolicy(p => p["rules"]![0]!["name"] = "Synthetic edit <&>");

File.WriteAllText(Path.Combine(outputDirectory, "created.mobileconfig"), created.Export());
File.WriteAllText(Path.Combine(outputDirectory, "created.json"), policy.Export());
File.WriteAllText(Path.Combine(outputDirectory, "edited.mobileconfig"), edited.Export());
File.WriteAllText(Path.Combine(outputDirectory, "edited.json"), edited.Policy.Export());
