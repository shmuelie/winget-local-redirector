using System.Text.Json;
using System.Text.Json.Nodes;
using Shmuelie.Dsc.Hosting;
using WingetRedirector.Core;
using WingetRedirector.Core.Dsc;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class DscResourceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public DscResourceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wlr-dsc-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "appsettings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Settings_PartialUpdatePreservesSiblingKeysAndIsIdempotent()
    {
        File.WriteAllText(_configPath, """
            {
              "$schema": "https://example.invalid/appsettings.schema.json",
              "Logging": { "LogLevel": { "Default": "Warning" } },
              "Redirector": {
                "Port": 50443,
                "DefaultOrganization": "https://dev.azure.com/contoso/",
                "CallerHeaderSecret": "initial-secret",
                "Packages": [
                  {
                    "PackageIdentifier": "Contoso.KeepMe",
                    "Project": "Proj",
                    "DefinitionId": 10,
                    "Installers": [{ "ArtifactName": "drop", "FilePattern": "*.msi" }]
                  }
                ]
              }
            }
            """);

        // Test detects drift only on requested fields.
        (int testExit, string testOut, string testErr) = RunDsc(
            ["settings", "test", "--config", _configPath],
            """{"Port": 50444, "BuildsPerPackage": 12}""");
        Assert.Equal(DscHostExitCodes.Success, testExit);
        Assert.Equal(string.Empty, testErr);
        string[] testLines = SplitLines(testOut);
        Assert.Equal(2, testLines.Length);
        JsonObject testState = JsonNode.Parse(testLines[0])!.AsObject();
        Assert.False(testState["_inDesiredState"]!.GetValue<bool>());
        Assert.Equal(50443, testState["Port"]!.GetValue<int>());
        JsonArray testDiff = JsonNode.Parse(testLines[1])!.AsArray();
        Assert.Equal(["Port", "BuildsPerPackage"], testDiff.Select(n => n!.GetValue<string>()).ToArray());

        // Set applies partial update without touching Logging, $schema, or Packages.
        (int setExit, string setOut, string setErr) = RunDsc(
            ["settings", "set", "--config", _configPath],
            """{"Port": 50444, "BuildsPerPackage": 12, "CallerHeaderSecret": null}""");
        Assert.Equal(DscHostExitCodes.Success, setExit);
        Assert.Equal(string.Empty, setErr);
        string[] setLines = SplitLines(setOut);
        Assert.Equal(2, setLines.Length);
        JsonObject afterState = JsonNode.Parse(setLines[0])!.AsObject();
        Assert.Equal(50444, afterState["Port"]!.GetValue<int>());
        Assert.Equal(12, afterState["BuildsPerPackage"]!.GetValue<int>());
        Assert.False(afterState.ContainsKey("CallerHeaderSecret"));
        Assert.False(afterState.ContainsKey("ConfigPath"));

        // Verify sibling keys survived on disk.
        JsonObject diskRoot = JsonNode.Parse(File.ReadAllText(_configPath))!.AsObject();
        Assert.Equal("https://example.invalid/appsettings.schema.json", diskRoot["$schema"]!.GetValue<string>());
        Assert.Equal("Warning", diskRoot["Logging"]!["LogLevel"]!["Default"]!.GetValue<string>());
        Assert.Single(diskRoot["Redirector"]!["Packages"]!.AsArray());

        // Second set is an idempotent no-op.
        (int set2Exit, string set2Out, _) = RunDsc(
            ["settings", "set", "--config", _configPath],
            """{"Port": 50444, "BuildsPerPackage": 12, "CallerHeaderSecret": null}""");
        Assert.Equal(DscHostExitCodes.Success, set2Exit);
        Assert.Empty(JsonNode.Parse(SplitLines(set2Out)[1])!.AsArray());
    }

    [Fact]
    public void Config_CreatesAndExportsCompleteRedirectorSection()
    {
        string input = $$"""
            {
              "ConfigPath": {{JsonSerializer.Serialize(_configPath, DscJsonContext.Default.JsonNode)}},
              "SourceIdentifier": "Contoso.Local",
              "Port": 51443,
              "DefaultOrganization": "https://dev.azure.com/contoso/",
              "Packages": [
                {
                  "PackageIdentifier": "Contoso.App",
                  "Project": "Main",
                  "DefinitionId": 42,
                  "Installers": [{ "ArtifactName": "drop", "FilePattern": "*.msix", "InstallerType": "msix" }]
                }
              ]
            }
            """;

        (int setExit, string setOut, string setErr) = RunDsc(["config", "set"], input);
        Assert.Equal(DscHostExitCodes.Success, setExit);
        Assert.Equal(string.Empty, setErr);
        JsonObject setState = JsonNode.Parse(SplitLines(setOut)[0])!.AsObject();
        Assert.Equal(_configPath, setState["ConfigPath"]!.GetValue<string>());
        Assert.Equal("Contoso.Local", setState["SourceIdentifier"]!.GetValue<string>());
        Assert.Single(setState["Packages"]!.AsArray());

        // Export via --config omits ConfigPath for portability.
        (int expExit, string expOut, _) = RunDsc(["config", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, expExit);
        string[] expLines = SplitLines(expOut);
        Assert.Single(expLines);
        JsonObject exported = JsonNode.Parse(expLines[0])!.AsObject();
        Assert.False(exported.ContainsKey("ConfigPath"));
        Assert.Equal(51443, exported["Port"]!.GetValue<int>());
        Assert.Single(exported["Packages"]!.AsArray());
    }

    [Fact]
    public void Package_SupportsGetTestSetPartialUpdateExportAndDelete()
    {
        // Get on missing config returns _exist: false.
        (int getMissingExit, string getMissingOut, _) = RunDsc(
            ["package", "get", "--config", _configPath],
            """{"PackageIdentifier": "Contoso.Tool"}""");
        Assert.Equal(DscHostExitCodes.Success, getMissingExit);
        JsonObject missingObj = JsonNode.Parse(getMissingOut)!.AsObject();
        Assert.False(missingObj["_exist"]!.GetValue<bool>());
        Assert.Equal("Contoso.Tool", missingObj["PackageIdentifier"]!.GetValue<string>());

        // Set adds the package.
        string addJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Project": "Tools",
              "DefinitionId": 77,
              "Branch": "refs/heads/main",
              "Installers": [
                { "ArtifactName": "drop", "FilePattern": "**/*.exe", "InstallerType": "portable" }
              ]
            }
            """;
        (int addExit, string addOut, string addErr) = RunDsc(["package", "set", "--config", _configPath], addJson);
        Assert.Equal(DscHostExitCodes.Success, addExit);
        Assert.Equal(string.Empty, addErr);
        JsonArray addDiff = JsonNode.Parse(SplitLines(addOut)[1])!.AsArray();
        Assert.Contains("_exist", addDiff.Select(n => n!.GetValue<string>()));

        // Partial update changes only BuildsCount and preserves Installers.
        (int updExit, string updOut, _) = RunDsc(
            ["package", "set", "--config", _configPath],
            """{"packageIdentifier": "contoso.tool", "BuildsCount": 8}""");
        Assert.Equal(DscHostExitCodes.Success, updExit);
        string[] updLines = SplitLines(updOut);
        JsonObject updState = JsonNode.Parse(updLines[0])!.AsObject();
        Assert.Equal(8, updState["BuildsCount"]!.GetValue<int>());
        Assert.Single(updState["Installers"]!.AsArray());
        Assert.Equal(["BuildsCount"], JsonNode.Parse(updLines[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // Test matches desired state after update.
        (int testOkExit, string testOkOut, _) = RunDsc(
            ["package", "test", "--config", _configPath],
            """{"PackageIdentifier": "Contoso.Tool", "BuildsCount": 8, "TrustManifestHashes": true}""");
        Assert.Equal(DscHostExitCodes.Success, testOkExit);
        Assert.True(JsonNode.Parse(SplitLines(testOkOut)[0])!["_inDesiredState"]!.GetValue<bool>());
        Assert.Empty(JsonNode.Parse(SplitLines(testOkOut)[1])!.AsArray());

        // Export returns 1 NDJSON line.
        (int expExit, string expOut, _) = RunDsc(["package", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, expExit);
        Assert.Single(SplitLines(expOut));

        // Remove via _exist: false.
        (int delExit, string delOut, _) = RunDsc(
            ["package", "set", "--config", _configPath],
            """{"PackageIdentifier": "Contoso.Tool", "_exist": false}""");
        Assert.Equal(DscHostExitCodes.Success, delExit);
        Assert.False(JsonNode.Parse(SplitLines(delOut)[0])!["_exist"]!.GetValue<bool>());
        Assert.Equal(["_exist"], JsonNode.Parse(SplitLines(delOut)[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // Test with _exist: false is now in desired state.
        (int testAbsentExit, string testAbsentOut, _) = RunDsc(
            ["package", "test", "--config", _configPath],
            """{"PackageIdentifier": "Contoso.Tool", "_exist": false}""");
        Assert.Equal(DscHostExitCodes.Success, testAbsentExit);
        Assert.True(JsonNode.Parse(SplitLines(testAbsentOut)[0])!["_inDesiredState"]!.GetValue<bool>());
    }

    [Fact]
    public void PipelineSource_FeedPackage_And_FeedSource_CompositeKeysAndDeleteWork()
    {
        // PipelineSource add + update with normalized org slash & root path.
        (int psAdd, _, string psAddErr) = RunDsc(
            ["pipeline-source", "set", "--config", _configPath],
            """{"Organization":"https://dev.azure.com/contoso/","Project":"Store","DefinitionId":500,"ManifestArtifactName":"manifests","ManifestRootPath":"/winget/","BuildsCount":3,"BuildTags":["release"],"BuildReasons":["PullRequest"],"BuildResults":["Succeeded","PartiallySucceeded"],"BuildNumberPattern":"release-*","BuildNumberRegex":"^release-\\d+$","RequiredStages":["Deploy"],"AllowStageWarnings":true}""");
        Assert.Equal(DscHostExitCodes.Success, psAdd);
        Assert.Equal(string.Empty, psAddErr);

        (int psUpd, string psUpdOut, _) = RunDsc(
            ["pipeline-source", "set", "--config", _configPath],
            """{"Organization":"https://dev.azure.com/contoso","Project":"store","DefinitionId":500,"ManifestArtifactName":"MANIFESTS","ManifestRootPath":"winget","BuildsCount":6,"BuildTags":["release"],"BuildReasons":["PullRequest"],"BuildResults":["Succeeded","PartiallySucceeded"],"BuildNumberPattern":"release-*","BuildNumberRegex":"^release-\\d+$","RequiredStages":["Deploy"],"AllowStageWarnings":true}""");
        Assert.Equal(DscHostExitCodes.Success, psUpd);
        Assert.Equal(["BuildsCount"], JsonNode.Parse(SplitLines(psUpdOut)[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        (int psExp, string psExpOut, _) = RunDsc(["pipeline-source", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, psExp);
        Assert.Single(SplitLines(psExpOut));

        // FeedPackage add with lowercase enum string + delete operation.
        (int fpAdd, string fpAddOut, string fpAddErr) = RunDsc(
            ["feed-package", "set", "--config", _configPath],
            """{"PackageIdentifier":"Contoso.Cli","Project":"Tools","Feed":"Tools-feed","FeedPackageName":"Contoso.Cli","Protocol":"nuget","VersionPattern":"2.*","ExcludeVersionPattern":"*-rc*","VersionFilterRegex":"^2\\.\\d+\\.\\d+$"}""");
        Assert.Equal(DscHostExitCodes.Success, fpAdd);
        Assert.Equal(string.Empty, fpAddErr);
        JsonObject fpState = JsonNode.Parse(SplitLines(fpAddOut)[0])!.AsObject();
        Assert.Equal("NuGet", fpState["Protocol"]!.GetValue<string>());
        Assert.Equal("2.*", fpState["VersionPattern"]!.GetValue<string>());
        Assert.Equal("*-rc*", fpState["ExcludeVersionPattern"]!.GetValue<string>());
        Assert.Equal(@"^2\.\d+\.\d+$", fpState["VersionFilterRegex"]!.GetValue<string>());

        (int fpDel, string fpDelOut, _) = RunDsc(
            ["feed-package", "delete", "--config", _configPath],
            """{"PackageIdentifier":"Contoso.Cli"}""");
        Assert.Equal(DscHostExitCodes.Success, fpDel);
        Assert.Equal(string.Empty, fpDelOut);

        (int fpExp, string fpExpOut, _) = RunDsc(["feed-package", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, fpExp);
        Assert.Empty(SplitLines(fpExpOut));

        // FeedSource differentiates distinct protocols on the same feed.
        (int fs1, _, _) = RunDsc(
            ["feed-source", "set", "--config", _configPath],
            """{"Feed":"Shared-feed","Protocol":"NuGet","MaxPackages":10,"PackageNamePattern":"Contoso.*","ExcludedPackageIdentifiers":["Contoso.Legacy*"],"VersionPattern":"1.*","ExcludeVersionPattern":"*-preview*","VersionFilterRegex":"^1\\.\\d+\\.\\d+$"}""");
        (int fs2, _, _) = RunDsc(
            ["feed-source", "set", "--config", _configPath],
            """{"Feed":"Shared-feed","Protocol":"Npm","MaxPackages":20}""");
        Assert.Equal(DscHostExitCodes.Success, fs1);
        Assert.Equal(DscHostExitCodes.Success, fs2);

        (int fsExp, string fsExpOut, _) = RunDsc(["feed-source", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, fsExp);
        string[] fsLines = SplitLines(fsExpOut);
        Assert.Equal(2, fsLines.Length);
        JsonObject nugetSource = fsLines
            .Select(line => JsonNode.Parse(line))
            .Select(n => n!.AsObject())
            .Single(o => string.Equals(o["Protocol"]?.GetValue<string>(), "NuGet", StringComparison.Ordinal));
        Assert.Equal("Contoso.*", nugetSource["PackageNamePattern"]!.GetValue<string>());
        Assert.Equal("Contoso.Legacy*", nugetSource["ExcludedPackageIdentifiers"]![0]!.GetValue<string>());
        Assert.Equal("1.*", nugetSource["VersionPattern"]!.GetValue<string>());
        Assert.Equal("*-preview*", nugetSource["ExcludeVersionPattern"]!.GetValue<string>());
        Assert.Equal(@"^1\.\d+\.\d+$", nugetSource["VersionFilterRegex"]!.GetValue<string>());

        // GitHubPackage + GitHubSource include advanced tag/branch filters and source exclusions.
        (int ghPkgSet, string ghPkgOut, string ghPkgErr) = RunDsc(
            ["github-package", "set", "--config", _configPath],
            """{"PackageIdentifier":"Contoso.GitHubApp","Repository":"contoso/app","TagPattern":"v*","ExcludeTagPattern":"*-nightly*","TagRegex":"^v\\d+\\.\\d+\\.\\d+$","ReleaseNamePattern":"Release *","TargetBranch":"main","Installers":[{"AssetPattern":"*.msix","InstallerType":"msix"}]}""");
        Assert.Equal(DscHostExitCodes.Success, ghPkgSet);
        Assert.Equal(string.Empty, ghPkgErr);
        JsonObject ghPkgState = JsonNode.Parse(SplitLines(ghPkgOut)[0])!.AsObject();
        Assert.Equal("*-nightly*", ghPkgState["ExcludeTagPattern"]!.GetValue<string>());
        Assert.Equal(@"^v\d+\.\d+\.\d+$", ghPkgState["TagRegex"]!.GetValue<string>());
        Assert.Equal("Release *", ghPkgState["ReleaseNamePattern"]!.GetValue<string>());
        Assert.Equal("main", ghPkgState["TargetBranch"]!.GetValue<string>());

        (int ghSrcSet, string ghSrcOut, string ghSrcErr) = RunDsc(
            ["github-source", "set", "--config", _configPath],
            """{"Repository":"contoso/manifests","AllowedPackageIdentifiers":["Contoso.*"],"ExcludedPackageIdentifiers":["Contoso.Legacy*"],"TagPattern":"v*","ExcludeTagPattern":"*-preview*","TagRegex":"^v\\d+\\.\\d+\\.\\d+$","ReleaseNamePattern":"Release *","TargetBranch":"main"}""");
        Assert.Equal(DscHostExitCodes.Success, ghSrcSet);
        Assert.Equal(string.Empty, ghSrcErr);
        JsonObject ghSrcState = JsonNode.Parse(SplitLines(ghSrcOut)[0])!.AsObject();
        Assert.Equal("Contoso.Legacy*", ghSrcState["ExcludedPackageIdentifiers"]![0]!.GetValue<string>());
        Assert.Equal("*-preview*", ghSrcState["ExcludeTagPattern"]!.GetValue<string>());
        Assert.Equal(@"^v\d+\.\d+\.\d+$", ghSrcState["TagRegex"]!.GetValue<string>());
        Assert.Equal("Release *", ghSrcState["ReleaseNamePattern"]!.GetValue<string>());
        Assert.Equal("main", ghSrcState["TargetBranch"]!.GetValue<string>());

        (int ghSrcExp, string ghSrcExpOut, _) = RunDsc(["github-source", "export", "--config", _configPath], null);
        Assert.Equal(DscHostExitCodes.Success, ghSrcExp);
        Assert.Single(SplitLines(ghSrcExpOut));
    }

    [Fact]
    public void ValidationAndInputErrors_FailClosedWithoutModifyingConfig()
    {
        File.WriteAllText(_configPath, """{"Redirector":{"Port":50443}}""");
        string before = File.ReadAllText(_configPath);

        (int invalidPortExit, _, string invalidPortErr) = RunDsc(
            ["settings", "set", "--config", _configPath],
            """{"Port": 70000}""");
        Assert.Equal(DscHostExitCodes.InvalidInput, invalidPortExit);
        Assert.Contains("Port", invalidPortErr, StringComparison.OrdinalIgnoreCase);

        (int invalidOrgExit, _, _) = RunDsc(
            ["settings", "set", "--config", _configPath],
            """{"DefaultOrganization": "http://insecure.example/"}""");
        Assert.Equal(DscHostExitCodes.InvalidInput, invalidOrgExit);

        (int unknownPropExit, _, string unknownPropErr) = RunDsc(
            ["settings", "set", "--config", _configPath],
            """{"NotARealProperty": true}""");
        Assert.Equal(DscHostExitCodes.InvalidInput, unknownPropExit);
        Assert.Contains("Unknown property", unknownPropErr, StringComparison.OrdinalIgnoreCase);

        (int badJsonExit, _, _) = RunDsc(["settings", "set", "--config", _configPath], "{not-json");
        Assert.Equal(DscHostExitCodes.InvalidInput, badJsonExit);

        (int unsupportedDeleteExit, _, _) = RunDsc(["settings", "delete", "--config", _configPath], "{}");
        Assert.Equal(DscHostExitCodes.Unsupported, unsupportedDeleteExit);

        Assert.Equal(before, File.ReadAllText(_configPath));
    }

    [Fact]
    public void SetWithWhatIf_ComputesDiffAndValidatesWithoutModifyingDisk()
    {
        File.WriteAllText(_configPath, """{"Redirector":{"Port":50443}}""");
        string before = File.ReadAllText(_configPath);

        (int whatIfExit, string whatIfOut, string whatIfErr) = RunDsc(
            ["settings", "set", "--what-if", "--config", _configPath],
            """{"Port": 50445, "BuildsPerPackage": 9}""");
        Assert.Equal(DscHostExitCodes.Success, whatIfExit);
        Assert.Equal(string.Empty, whatIfErr);
        string[] lines = SplitLines(whatIfOut);
        Assert.Equal(2, lines.Length);
        Assert.Equal(50445, JsonNode.Parse(lines[0])!["Port"]!.GetValue<int>());
        Assert.Equal(["Port", "BuildsPerPackage"], JsonNode.Parse(lines[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(before, File.ReadAllText(_configPath));

        (int invalidWhatIfExit, _, _) = RunDsc(
            ["settings", "set", "--what-if", "--config", _configPath],
            """{"Port": 70000}""");
        Assert.Equal(DscHostExitCodes.InvalidInput, invalidWhatIfExit);
        Assert.Equal(before, File.ReadAllText(_configPath));
    }

    [Fact]
    public void JsonRpcServer_HandlesInitializeGetSetWhatIfAndExportOverStdio()
    {
        string rpcInput = string.Join(
            '\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersions":[1]}}""",
            """{"jsonrpc":"2.0","id":2,"method":"dsc_invoke","params":{"operation":"whatIf","resourceType":"Shmuelie.WinGetLocalRedirector/Settings","properties":{"Port":52444}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"dsc_invoke","params":{"operation":"set","resourceType":"Shmuelie.WinGetLocalRedirector/Settings","properties":{"Port":52443,"BuildsPerPackage":7}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"dsc_invoke","params":{"operation":"get","resourceType":"Shmuelie.WinGetLocalRedirector/Settings","properties":{}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"dsc_invoke","params":{"operation":"export","resourceType":"Shmuelie.WinGetLocalRedirector/Settings"}}""",
            """{"jsonrpc":"2.0","id":6,"method":"shutdown"}""",
            """{"jsonrpc":"2.0","method":"exit"}""") + "\n";

        (int exit, string stdout, string stderr) = RunDsc(["rpc", "--config", _configPath], rpcInput);
        Assert.Equal(DscHostExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderr);

        string[] responses = SplitLines(stdout);
        Assert.Equal(6, responses.Length);

        JsonObject initResp = JsonNode.Parse(responses[0])!.AsObject();
        Assert.Equal(1, initResp["result"]!["protocolVersion"]!.GetValue<int>());

        JsonObject whatIfResp = JsonNode.Parse(responses[1])!.AsObject();
        Assert.Equal(52444, whatIfResp["result"]!["actualState"]!["Port"]!.GetValue<int>());
        Assert.Equal(["Port"], whatIfResp["result"]!["diff"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        JsonObject setResp = JsonNode.Parse(responses[2])!.AsObject();
        Assert.Equal(52443, setResp["result"]!["actualState"]!["Port"]!.GetValue<int>());
        Assert.Contains("Port", setResp["result"]!["diff"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("BuildsPerPackage", setResp["result"]!["diff"]!.AsArray().Select(n => n!.GetValue<string>()));

        JsonObject getResp = JsonNode.Parse(responses[3])!.AsObject();
        Assert.Equal(52443, getResp["result"]!["Port"]!.GetValue<int>());
        Assert.Equal(7, getResp["result"]!["BuildsPerPackage"]!.GetValue<int>());

        JsonObject exportResp = JsonNode.Parse(responses[4])!.AsObject();
        Assert.Single(exportResp["result"]!.AsArray());
    }

    [Fact]
    public void AllResources_EmitValidDraft202012SchemasAndGeneratedManifests()
    {
        foreach (string resourceName in DscCommandRunner.ResourceNames)
        {
            (int exit, string stdout, string stderr) = RunDsc([resourceName, "schema"], null);
            Assert.Equal(DscHostExitCodes.Success, exit);
            Assert.Equal(string.Empty, stderr);

            JsonObject schema = JsonNode.Parse(stdout)!.AsObject();
            Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema["$schema"]!.GetValue<string>());
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());

            JsonObject props = schema["properties"]!.AsObject();
            Assert.True(props.ContainsKey("_inDesiredState"));

            if (resourceName == "startup")
            {
                Assert.True(props.ContainsKey("Enabled"));
                Assert.True(props.ContainsKey("State"));
                Assert.True(props["State"]!["readOnly"]!.GetValue<bool>());
            }
            else if (resourceName is "settings" or "config")
            {
                Assert.True(props.ContainsKey("ConfigPath"));
                JsonObject portSchema = props["Port"]!.AsObject();
                Assert.Equal(1, portSchema["minimum"]!.GetValue<int>());
                Assert.Equal(65535, portSchema["maximum"]!.GetValue<int>());
            }
            else
            {
                Assert.True(props.ContainsKey("ConfigPath"));
                Assert.True(props.ContainsKey("_exist"));
                Assert.True(props["_exist"]!["default"]!.GetValue<bool>());
                Assert.NotEmpty(schema["required"]!.AsArray());
            }
        }

        string exportDir = Path.Combine(_tempDir, "manifests-cli");
        (int expExit, string expOut, string expErr) = RunDsc(
            ["manifest", "export", "--dir", exportDir, "--executable", "wlr.exe", "--version", "0.6.0"],
            null);
        Assert.Equal(DscHostExitCodes.Success, expExit);
        Assert.Equal(string.Empty, expErr);
        Assert.Equal(DscCommandRunner.ResourceNames.Count, SplitLines(expOut).Length);

        string[] manifestFiles = Directory.GetFiles(exportDir, "*.dsc.resource.json");
        Assert.Equal(DscCommandRunner.ResourceNames.Count, manifestFiles.Length);

        foreach (string manifestPath in manifestFiles)
        {
            JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            Assert.StartsWith("Shmuelie.WinGetLocalRedirector/", manifest["type"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("0.6.0", manifest["version"]!.GetValue<string>());
            Assert.Equal("wlr.exe", manifest["get"]!["executable"]!.GetValue<string>());
            Assert.Equal("dsc", manifest["get"]!["args"]![0]!.GetValue<string>());
            Assert.Equal("stdin", manifest["get"]!["input"]!.GetValue<string>());
            Assert.Equal("stateAndDiff", manifest["test"]!["return"]!.GetValue<string>());
            Assert.Equal("stateAndDiff", manifest["set"]!["return"]!.GetValue<string>());
            Assert.True(manifest["set"]!["implementsPretest"]!.GetValue<bool>());
            Assert.Null(manifest["jsonrpc"]);
            Assert.NotNull(manifest["schema"]!["command"]);
            Assert.Equal("dsc", manifest["schema"]!["command"]!["args"]![0]!.GetValue<string>());
        }

        // Verify --transport both includes dsc-prefixed JSON-RPC 2.0 transport declaration.
        (int printExit, string printOut, string printErr) = RunDsc(
            ["manifest", "print", "--resource", "package", "--executable", "wlr.exe", "--version", "0.6.0", "--transport", "both"],
            null);
        Assert.Equal(DscHostExitCodes.Success, printExit);
        Assert.Equal(string.Empty, printErr);
        JsonObject bothManifest = JsonNode.Parse(printOut)!.AsObject();
        Assert.Equal("wlr.exe", bothManifest["jsonrpc"]!["executable"]!.GetValue<string>());
        Assert.Equal(["dsc", "rpc"], bothManifest["jsonrpc"]!["args"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
    }

    private (int ExitCode, string Stdout, string Stderr) RunDsc(string[] args, string? stdinJson)
    {
        using var stdin = new StringReader(stdinJson ?? string.Empty);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = DscCommandRunner.Run(args, _configPath, stdin, stdout, stderr, isStdinRedirected: stdinJson is not null);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string[] SplitLines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
