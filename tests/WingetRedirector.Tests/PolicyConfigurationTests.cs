using System.Text.Json.Nodes;
using System.Xml.Linq;
using WingetRedirector.Core;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class PolicyConfigurationTests : IDisposable
{
    private readonly string _tempDir;

    public PolicyConfigurationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wlr-policy-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveEffectiveOptions_EnforcesFullSixLayerPrecedence()
    {
        string programDataPath = Path.Combine(_tempDir, "programdata.json");
        File.WriteAllText(programDataPath, """
            {
              "Redirector": {
                "SourceIdentifier": "ProgramData.Source",
                "Port": 51003,
                "DefaultOrganization": "https://dev.azure.com/programdata/",
                "BuildsPerPackage": 13,
                "MetadataCacheTtlSeconds": 333
              }
            }
            """);

        var bundled = new RedirectorOptions
        {
            SourceIdentifier = "Bundled.Source",
            Port = 51006,
            DefaultOrganization = "https://dev.azure.com/bundled/",
            DefaultTenantId = "bundled-tenant",
            BuildsPerPackage = 6,
        };

        var userFile = new RedirectorOptions
        {
            SourceIdentifier = "UserFile.Source",
            Port = 51005,
            DefaultOrganization = "https://dev.azure.com/userfile/",
            DefaultTenantId = "user-tenant",
            BuildsPerPackage = 5,
            MaxInspectedCacheEntries = 555,
        };

        var cliEnv = new RedirectorOptions
        {
            SourceIdentifier = "CliEnv.Source",
            Port = 51004,
            DefaultOrganization = "https://dev.azure.com/clienv/",
            BuildsPerPackage = 4,
            MaxInspectedCacheEntries = 444,
        };

        var reg = new FakePolicyRegistryReader();
        reg.Set(PolicyHive.CurrentUser, new Dictionary<string, object>
        {
            ["SourceIdentifier"] = "Hkcu.Source",
            ["Port"] = 51002,
            ["BuildsPerPackage"] = 12,
        });
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["SourceIdentifier"] = "Hklm.Source",
            ["Port"] = 51001,
        });

        EffectiveConfigurationResult res = PolicyConfigurationResolver.ResolveEffectiveOptions(
            bundledDefaults: bundled,
            userFileOptions: userFile,
            cliAndEnvOptions: cliEnv,
            machineConfigPath: programDataPath,
            registryReader: reg);

        // Layer 1 (HKLM) wins over all
        Assert.Equal("Hklm.Source", res.Options.SourceIdentifier);
        Assert.Equal(51001, res.Options.Port);
        Assert.Equal(51001, res.PolicyStatus.EnforcedPort);

        // Layer 2 (HKCU) wins over ProgramData/CLI/User/Bundled
        Assert.Equal(12, res.Options.BuildsPerPackage);

        // Layer 3 (ProgramData JSON) wins over CLI/User/Bundled
        Assert.Equal("https://dev.azure.com/programdata/", res.Options.DefaultOrganization);
        Assert.Equal(333, res.Options.MetadataCacheTtlSeconds);

        // Layer 4 (CLI/env) wins over User/Bundled when AllowUserConfig=true
        Assert.Equal(444, res.Options.MaxInspectedCacheEntries);

        // Layer 5 (User file) wins over Bundled when AllowUserConfig=true
        Assert.Equal("user-tenant", res.Options.DefaultTenantId);

        Assert.True(res.PolicyStatus.IsPolicyActive);
        Assert.True(res.PolicyStatus.AllowUserConfig);
        Assert.True(res.PolicyStatus.AllowUserSources);
        Assert.Equal(["MachinePolicyRegistry", "UserPolicyRegistry", "ProgramDataJson"], res.PolicyStatus.ActiveLayers);
    }

    [Fact]
    public void ResolveEffectiveOptions_MergesCollectionsDeterministicallyAndEnforcesSeparateLockdownFlags()
    {
        var userOptions = new RedirectorOptions
        {
            SourceIdentifier = "User.Custom",
            Port = 52000,
            Packages =
            [
                new PackageMappingConfig
                {
                    PackageIdentifier = "Contoso.Shared",
                    Project = "UserProj",
                    DefinitionId = 1,
                    Installers = [new InstallerMappingConfig { ArtifactName = "drop", FilePattern = "*.msix" }],
                },
                new PackageMappingConfig
                {
                    PackageIdentifier = "User.Only",
                    Project = "UserProj",
                    DefinitionId = 2,
                    Installers = [new InstallerMappingConfig { ArtifactName = "drop", FilePattern = "*.msi" }],
                },
            ],
            NuGetPackages =
            [
                new NuGetPackageConfig
                {
                    PackageIdentifier = "User.NuGetTool",
                    ServiceIndexUrl = "https://api.nuget.org/v3/index.json",
                    NuGetPackageId = "user-tool",
                },
            ],
        };

        var reg = new FakePolicyRegistryReader();
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["PackagesJson"] = """
                [
                  {
                    "PackageIdentifier": "Contoso.Shared",
                    "Project": "PolicyProj",
                    "DefinitionId": 99,
                    "Installers": [{ "ArtifactName": "drop", "FilePattern": "*.msix" }]
                  }
                ]
                """,
            ["NuGetPackagesJson"] = """
                [
                  {
                    "PackageIdentifier": "Corp.Tool",
                    "ServiceIndexUrl": "https://api.nuget.org/v3/index.json",
                    "NuGetPackageId": "corp-tool"
                  }
                ]
                """,
        });

        // Default (AllowUserConfig=true, AllowUserSources=true): merges collections, policy wins on Contoso.Shared.
        EffectiveConfigurationResult merged = PolicyConfigurationResolver.ResolveEffectiveOptions(
            null, userOptions, null, Path.Combine(_tempDir, "missing.json"), reg);
        Assert.Equal("User.Custom", merged.Options.SourceIdentifier);
        Assert.Equal(52000, merged.Options.Port);
        Assert.Equal(2, merged.Options.Packages.Count);
        Assert.Equal("PolicyProj", Assert.Single(merged.Options.Packages, p => p.PackageIdentifier == "Contoso.Shared").Project);
        Assert.Contains(merged.Options.Packages, p => p.PackageIdentifier == "User.Only");
        Assert.Equal(2, merged.Options.NuGetPackages.Count);

        // Lock scalars only (AllowUserConfig=0, AllowUserSources=1): user scalars ignored, user sources still merged.
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["AllowUserConfig"] = 0,
            ["AllowUserSources"] = 1,
            ["PackagesJson"] = """
                [{"PackageIdentifier":"Contoso.Shared","Project":"PolicyProj","DefinitionId":99,"Installers":[{"ArtifactName":"drop","FilePattern":"*.msix"}]}]
                """,
        });
        EffectiveConfigurationResult scalarsLocked = PolicyConfigurationResolver.ResolveEffectiveOptions(
            null, userOptions, null, Path.Combine(_tempDir, "missing.json"), reg);
        Assert.Equal("Local.AdoRedirector", scalarsLocked.Options.SourceIdentifier);
        Assert.Equal(47443, scalarsLocked.Options.Port);
        Assert.Equal(2, scalarsLocked.Options.Packages.Count);
        Assert.False(scalarsLocked.PolicyStatus.AllowUserConfig);
        Assert.True(scalarsLocked.PolicyStatus.AllowUserSources);

        // Lock sources only (AllowUserConfig=1, AllowUserSources=0): user scalars honored, user sources dropped.
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["AllowUserConfig"] = 1,
            ["AllowUserSources"] = 0,
            ["PackagesJson"] = """
                [{"PackageIdentifier":"Contoso.Shared","Project":"PolicyProj","DefinitionId":99,"Installers":[{"ArtifactName":"drop","FilePattern":"*.msix"}]}]
                """,
        });
        EffectiveConfigurationResult sourcesLocked = PolicyConfigurationResolver.ResolveEffectiveOptions(
            null, userOptions, null, Path.Combine(_tempDir, "missing.json"), reg);
        Assert.Equal("User.Custom", sourcesLocked.Options.SourceIdentifier);
        Assert.Single(sourcesLocked.Options.Packages);
        Assert.Equal("Contoso.Shared", sourcesLocked.Options.Packages[0].PackageIdentifier);
        Assert.Empty(sourcesLocked.Options.NuGetPackages);
    }

    [Fact]
    public void ResolveEffectiveOptions_FailsClosedOnMalformedOrMissingPolicy()
    {
        // Missing explicit PolicyConfigPath fails closed.
        var missingPathReg = new FakePolicyRegistryReader();
        missingPathReg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["PolicyConfigPath"] = Path.Combine(_tempDir, "does-not-exist.json"),
        });
        Assert.Throws<PolicyConfigurationException>(() =>
            PolicyConfigurationResolver.ResolveEffectiveOptions(null, null, null, null, missingPathReg));

        // Malformed registry JSON fails closed.
        var badJsonReg = new FakePolicyRegistryReader();
        badJsonReg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["PackagesJson"] = "{not-an-array",
        });
        Assert.Throws<PolicyConfigurationException>(() =>
            PolicyConfigurationResolver.ResolveEffectiveOptions(null, null, null, null, badJsonReg));

        // Invalid AllowUserConfig DWORD fails closed.
        var badDwordReg = new FakePolicyRegistryReader();
        badDwordReg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["AllowUserConfig"] = 42,
        });
        Assert.Throws<PolicyConfigurationException>(() =>
            PolicyConfigurationResolver.ResolveEffectiveOptions(null, null, null, null, badDwordReg));

        // Validation failure never leaks CallerHeaderSecret in error message.
        var invalidUrlReg = new FakePolicyRegistryReader();
        invalidUrlReg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["CallerHeaderSecret"] = "super-sensitive-secret-xyz",
            ["DefaultOrganization"] = "http://insecure.example/",
        });
        PolicyConfigurationException ex = Assert.Throws<PolicyConfigurationException>(() =>
            PolicyConfigurationResolver.ResolveEffectiveOptions(null, null, null, null, invalidUrlReg));
        Assert.DoesNotContain("super-sensitive-secret-xyz", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceCommandRunner_UsesPolicyMergedEffectiveConfig()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string userCfg = Path.Combine(_tempDir, "user-appsettings.json");
        File.WriteAllText(userCfg, """
            {
              "Redirector": {
                "SourceIdentifier": "User.Source",
                "Port": 47443
              }
            }
            """);

        var reg = new FakePolicyRegistryReader();
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["SourceIdentifier"] = "Corp.WinGet",
            ["Port"] = 55443,
        });

        var runner = new FakeProcessRunner(new ProcessRunResult(
            0,
            """{"Arg":"https://localhost:55443","Data":"","Explicit":false,"Identifier":"Corp.WinGet","Name":"Corp.WinGet","Type":"Microsoft.Rest"}""",
            string.Empty,
            NotFound: false));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await SourceCommandRunner.RunAsync(
            ["status", "--config", userCfg, "--json"],
            userCfg,
            stdout,
            stderr,
            processRunner: runner,
            policyRegistryReader: reg,
            machineConfigPath: Path.Combine(_tempDir, "no-programdata.json"),
            cancellationToken: ct);

        Assert.Equal(0, exit);
        JsonObject status = JsonNode.Parse(stdout.ToString())!.AsObject();
        Assert.Equal("Corp.WinGet", status["Name"]!.GetValue<string>());
        Assert.Equal("https://localhost:55443", status["ExpectedUrl"]!.GetValue<string>());
        Assert.True(status["UrlMatches"]!.GetValue<bool>());
    }

    [Fact]
    public void TrayMenu_IndicatesActivePolicyAndDisablesOpenUserConfigWhenLocked()
    {
        var activeUnlocked = new TrayMenuState(
            "0.7.1", true, HttpsCertificateStatus.Trusted, "https://localhost:47443", 2, 1, 0, false, false,
            IsPolicyActive: true, AllowUserConfig: true, AllowUserSources: true);
        IReadOnlyList<TrayMenuItem> items1 = TrayApplicationContext.BuildMenuItems(activeUnlocked);
        Assert.Equal("MDM Policy", Assert.Single(items1, i => i.Id == TrayApplicationContext.MenuStatusPolicy).Text);
        Assert.True(Assert.Single(items1, i => i.Id == TrayApplicationContext.MenuOpenConfig).IsEnabled);

        var fullyLocked = activeUnlocked with { AllowUserConfig = false, AllowUserSources = false };
        IReadOnlyList<TrayMenuItem> items2 = TrayApplicationContext.BuildMenuItems(fullyLocked);
        Assert.Equal("MDM Policy (Locked)", Assert.Single(items2, i => i.Id == TrayApplicationContext.MenuStatusPolicy).Text);
        TrayMenuItem openCfg = Assert.Single(items2, i => i.Id == TrayApplicationContext.MenuOpenConfig);
        Assert.False(openCfg.IsEnabled);
        Assert.Contains("Locked", openCfg.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PolicyResolver_EnforcesHttpsCertificateJsonAndBlocksUserCertWhenLocked()
    {
        var userOptions = new RedirectorOptions
        {
            Port = 51443,
            HttpsCertificate = new HttpsCertificateConfig
            {
                Subject = "user-localhost",
                Location = "CurrentUser",
            },
        };

        string policyThumb = new('A', 40);
        var reg = new FakePolicyRegistryReader();
        reg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["AllowUserConfig"] = 0,
            ["Port"] = 48443,
            ["HttpsCertificateJson"] = $$"""{"Thumbprint":"{{policyThumb}}","Store":"My","Location":"LocalMachine"}""",
        });

        EffectiveConfigurationResult resolved = PolicyConfigurationResolver.ResolveEffectiveOptions(
            bundledDefaults: null,
            userFileOptions: userOptions,
            cliAndEnvOptions: null,
            machineConfigPath: Path.Combine(_tempDir, "missing.json"),
            registryReader: reg);

        Assert.Equal(48443, resolved.Options.Port);
        Assert.NotNull(resolved.Options.HttpsCertificate);
        Assert.Equal(policyThumb, resolved.Options.HttpsCertificate!.Thumbprint);
        Assert.Equal("LocalMachine", resolved.Options.HttpsCertificate.Location);
        Assert.Null(resolved.Options.HttpsCertificate.Subject);

        // When AllowUserConfig=0 and no policy HttpsCertificate is set, user HttpsCertificate is dropped.
        var lockedNoCertReg = new FakePolicyRegistryReader();
        lockedNoCertReg.Set(PolicyHive.LocalMachine, new Dictionary<string, object>
        {
            ["AllowUserConfig"] = 0,
            ["Port"] = 48443,
        });
        EffectiveConfigurationResult lockedNoCert = PolicyConfigurationResolver.ResolveEffectiveOptions(
            bundledDefaults: null,
            userFileOptions: userOptions,
            cliAndEnvOptions: null,
            machineConfigPath: Path.Combine(_tempDir, "missing.json"),
            registryReader: lockedNoCertReg);
        Assert.Null(lockedNoCert.Options.HttpsCertificate);
    }

    [Fact]
    public void AdmxAndAdmlTemplates_ValidateStructureAndCrossReferences()
    {
        string repoRoot = FindRepoRoot();
        string admxPath = Path.Combine(repoRoot, "packaging", "admx", "WingetLocalRedirector.admx");
        string admlPath = Path.Combine(repoRoot, "packaging", "admx", "en-US", "WingetLocalRedirector.adml");
        Assert.True(File.Exists(admxPath), $"Missing ADMX template at '{admxPath}'.");
        Assert.True(File.Exists(admlPath), $"Missing ADML template at '{admlPath}'.");

        XNamespace ns = "http://schemas.microsoft.com/GroupPolicy/2006/07/PolicyDefinitions";
        XDocument admx = XDocument.Load(admxPath);
        XDocument adml = XDocument.Load(admlPath);

        Assert.Equal(ns + "policyDefinitions", admx.Root!.Name);
        Assert.Equal(ns + "policyDefinitionResources", adml.Root!.Name);

        HashSet<string> strings = adml.Descendants(ns + "string")
            .Select(e => e.Attribute("id")?.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> presentations = adml.Descendants(ns + "presentation")
            .ToDictionary(
                p => p.Attribute("id")!.Value,
                p => p.Elements().Select(e => e.Attribute("refId")?.Value).Where(s => s is not null).Select(s => s!).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

        HashSet<string> categories = admx.Descendants(ns + "category")
            .Select(e => e.Attribute("name")!.Value)
            .ToHashSet(StringComparer.Ordinal);

        List<XElement> policies = admx.Descendants(ns + "policy").ToList();
        Assert.True(policies.Count >= 20, "Expected all scalar, lockdown, and JSON catalog policies in ADMX.");

        foreach (XElement cat in admx.Descendants(ns + "category"))
        {
            AssertStringRef(cat.Attribute("displayName")?.Value, strings);
            AssertStringRef(cat.Attribute("explainText")?.Value, strings);
        }

        foreach (XElement policy in policies)
        {
            Assert.Equal(PolicyConfigurationResolver.PolicyRegistrySubKey, policy.Attribute("key")?.Value);
            AssertStringRef(policy.Attribute("displayName")?.Value, strings);
            AssertStringRef(policy.Attribute("explainText")?.Value, strings);

            string parentCat = policy.Element(ns + "parentCategory")!.Attribute("ref")!.Value;
            Assert.Contains(parentCat, categories);

            string? presAttr = policy.Attribute("presentation")?.Value;
            if (!string.IsNullOrWhiteSpace(presAttr))
            {
                Assert.StartsWith("$(presentation.", presAttr, StringComparison.Ordinal);
                string presId = presAttr["$(presentation.".Length..^1];
                Assert.True(presentations.TryGetValue(presId, out HashSet<string>? refIds), $"Missing presentation '{presId}' in ADML.");

                foreach (XElement elem in policy.Element(ns + "elements")?.Elements() ?? [])
                {
                    string elemId = elem.Attribute("id")!.Value;
                    Assert.Contains(elemId, refIds!);
                }
            }
        }
    }

    private static void AssertStringRef(string? attrValue, HashSet<string> strings)
    {
        Assert.False(string.IsNullOrWhiteSpace(attrValue));
        Assert.StartsWith("$(string.", attrValue!, StringComparison.Ordinal);
        Assert.EndsWith(")", attrValue!, StringComparison.Ordinal);
        string id = attrValue!["$(string.".Length..^1];
        Assert.Contains(id, strings);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WingetLocalRedirector.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate WingetLocalRedirector.slnx.");
    }

    private sealed class FakePolicyRegistryReader : IPolicyRegistryReader
    {
        private readonly Dictionary<PolicyHive, Dictionary<string, object>> _hives = [];

        public void Set(PolicyHive hive, Dictionary<string, object> values)
            => _hives[hive] = new Dictionary<string, object>(values, StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, object>? ReadValues(PolicyHive hive, string subKeyPath)
            => _hives.TryGetValue(hive, out Dictionary<string, object>? values) ? values : null;
    }

    private sealed class FakeProcessRunner(ProcessRunResult result) : IExternalProcessRunner
    {
        public bool IsElevated() => true;

        public Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, bool runElevated, CancellationToken cancellationToken = default)
            => Task.FromResult(result);
    }
}
