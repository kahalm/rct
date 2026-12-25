using System.Text.RegularExpressions;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>
/// Regeln für <c>.github/workflows</c>: Rechte nur je Job, Actions nur per Commit-SHA, und der Android-Signaturschlüssel
/// liegt allein im <c>sign</c>-Job – ohne npm, ohne Checkout, ohne Fremd-Action. Braucht keine Datenbank.
/// </summary>
public class CiWorkflowTests
{
    private const string Android = "android-twa.yml";
    private const string Docker = "docker.yml";
    private const string Tests = "test.yml";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "compose.yml"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), .. parts]));

    /// <summary>Ein Workflow ohne Kommentarzeilen: geprüft wird, was läuft.</summary>
    private static string Workflow(string file) =>
        string.Join('\n', Read(".github", "workflows", file).Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        foreach (var f in Directory.GetFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml")) data.Add(Path.GetFileName(f));
        return data;
    }

    private static Dictionary<string, string> Jobs(string file)
    {
        var text = Workflow(file);
        return Regex.Matches(text[text.IndexOf("\njobs:", StringComparison.Ordinal)..],
                @"(?ms)^  (?<name>[a-z][a-z0-9-]*):\s*$(?<body>.*?)(?=^  [a-z]|\z)")
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["body"].Value);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ActionsArePinnedByCommitSha(string file)
    {
        var uses = Regex.Matches(Workflow(file), @"(?m)^\s*(?:- )?uses:\s*(.+)$").Select(m => m.Groups[1].Value.Trim()).ToList();
        Assert.NotEmpty(uses);
        foreach (var use in uses.Where(u => !u.StartsWith("./", StringComparison.Ordinal)))
            Assert.Matches(@"^[\w.-]+/[\w.-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$", use);
    }

    /// <summary>Dieselbe Action hat in allen Dateien denselben Stand.</summary>
    [Fact]
    public void AnActionHasOnePinAcrossAllWorkflows()
    {
        var pins = Directory.GetFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml")
            .SelectMany(f => Regex.Matches(Workflow(Path.GetFileName(f)), @"uses:\s*([\w.-]+/[\w.-]+)@(\S+)"))
            .GroupBy(m => m.Groups[1].Value, m => m.Groups[2].Value);
        foreach (var action in pins) Assert.Single(action.Distinct());
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void PermissionsAreGrantedPerJob_AndEveryJobHasATimeout(string file)
    {
        Assert.Matches(@"(?m)^permissions: \{\}\s*$", Workflow(file));
        foreach (var (name, body) in Jobs(file))
        {
            Assert.True(Regex.IsMatch(body, @"(?m)^    permissions:\s*$"), $"{file}/{name} ohne permissions");
            Assert.DoesNotContain("contents: write", body);
            if (!Regex.IsMatch(body, @"(?m)^    uses:"))   // ein aufgerufener Workflow trägt die Grenze selbst
                Assert.True(Regex.IsMatch(body, @"(?m)^    timeout-minutes: \d+\s*$"), $"{file}/{name} ohne timeout-minutes");
        }
    }

    /// <summary>Geheimnisse stehen in <c>env:</c>/<c>with:</c>, nie im Text eines Skripts.</summary>
    [Theory]
    [MemberData(nameof(Files))]
    public void SecretsAreNeverPartOfAScript(string file)
    {
        foreach (var line in Workflow(file).Split('\n').Where(l => l.Contains("secrets.", StringComparison.Ordinal)))
            Assert.Matches(@"^\s+[A-Za-z0-9_]+: \$\{\{ secrets\.[A-Z0-9_]+ \}\}$", line);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void CheckoutLeavesNoTokenBehind(string file)
    {
        foreach (Match m in Regex.Matches(Workflow(file), @"uses:\s*actions/checkout@[^\n]*\n(?<next>[^\n]*\n[^\n]*)"))
            Assert.Matches(@"^\s+with:\n\s+persist-credentials: false\s*$", m.Groups["next"].Value);
    }

    /// <summary>
    /// Der aufrufende Job muss jedes Recht gewähren, das ein Job in test.yml verlangt – sonst startet der ganze Lauf nicht.
    /// </summary>
    [Fact]
    public void TheCallerGrantsWhatTheTestWorkflowNeeds()
    {
        static HashSet<string> Scopes(string body) =>
            Regex.Matches(body, @"(?m)^      ([a-z-]+: (?:read|write))\s*$").Select(m => m.Groups[1].Value).ToHashSet();
        var caller = Jobs(Docker)["tests"];
        Assert.Contains("uses: ./.github/workflows/test.yml", caller);
        foreach (var body in Jobs(Tests).Values) Assert.Subset(Scopes(caller), Scopes(body));
        foreach (var name in new[] { "build-api", "build-frontend" })
        {
            Assert.Equal(new HashSet<string> { "contents: read", "packages: write" }, Scopes(Jobs(Docker)[name]));
            Assert.Contains("needs: tests", Jobs(Docker)[name]);
        }
    }

    /// <summary>Die Abhängigkeiten werden jede Woche geprüft. Ein Befund im Ausgelieferten macht den Lauf rot, hält aber keinen Bau auf;
    /// kein Lockfile fehlt.</summary>
    [Fact]
    public void DependenciesAreAuditedEveryWeek()
    {
        var text = Workflow("audit.yml");
        Assert.Matches(@"(?m)^    - cron: '\d+ \d+ \* \* [0-6]'\s*$", text);
        Assert.Contains("workflow_dispatch:", text);
        Assert.DoesNotContain("continue-on-error", text);
        Assert.DoesNotContain("audit", Workflow(Docker));

        var jobs = Jobs("audit.yml");
        Assert.Contains("dotnet list src/api/Rct.Api/Rct.Api.csproj package --vulnerable --include-transitive", jobs["nuget"]);
        Assert.Matches(@"working-directory: src/frontend/app\n(?s:.*)npm audit --audit-level=high --omit=dev(?s:.*)exit 1", jobs["npm"]);
        var locked = Directory.GetFiles(RepoRoot(), "package-lock.json", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(RepoRoot(), Path.GetDirectoryName(f)!).Replace('\\', '/')).Where(d => !d.Contains("node_modules")).Order(StringComparer.Ordinal);
        Assert.Contains($"for dir in {string.Join(' ', locked)}; do", jobs["npm"]);
    }

    /// <summary><c>dotnet list</c> endet auch mit Befund mit 0; gesucht wird die Schwere vor der Adresse, auch in Folgezeilen eines Pakets.</summary>
    [Theory]
    [InlineData("   > MimeKit      4.1.0   4.1.0   High       https://github.com/advisories/GHSA-1", true)]
    [InlineData("                                  Critical   https://github.com/advisories/GHSA-2", true)]
    [InlineData("   > Some.High    4.1.0   4.1.0   Moderate   https://github.com/advisories/GHSA-3", false)]
    [InlineData("The given project `Rct.Api` has no vulnerable packages given the current sources.", false)]
    public void TheNuGetAuditFindsHighAndCritical(string line, bool found)
    {
        var pattern = Regex.Match(Jobs("audit.yml")["nuget"], @"grep -Eq '([^']+)'").Groups[1].Value;
        Assert.NotEqual("", pattern);
        Assert.Equal(found, Regex.IsMatch(line, pattern));
    }

    [Fact]
    public void Android_OnlyTheSignJobSeesTheSigningKey()
    {
        var jobs = Jobs(Android);
        Assert.Equal(["build", "sign"], jobs.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secrets.", jobs["build"]);

        var sign = jobs["sign"];
        foreach (var secret in new[] { "ANDROID_KEYSTORE_BASE64", "ANDROID_KEYSTORE_PASSWORD", "ANDROID_KEY_PASSWORD" })
            Assert.Contains($"secrets.{secret}", sign);
        Assert.DoesNotContain("npm", sign);
        Assert.DoesNotContain("npx", sign);
        Assert.DoesNotContain("bubblewrap", sign, StringComparison.OrdinalIgnoreCase);
        foreach (Match use in Regex.Matches(sign, @"uses:\s*(\S+)@"))
            Assert.Contains(use.Groups[1].Value, new[] { "actions/download-artifact", "actions/upload-artifact" });
        Assert.Contains("--ks-pass env:", sign);
        Assert.Contains("-storepass:env", sign);
    }

    [Fact]
    public void Android_BuildsUnsignedFromTheLockfile()
    {
        var build = Jobs(Android)["build"];
        Assert.Contains("npm ci --ignore-scripts", build);
        Assert.DoesNotContain("npm install", build);
        Assert.Contains("--skipSigning", build);

        var lockfile = Read("twa", "bubblewrap", "package-lock.json");
        var version = Regex.Match(Read("twa", "bubblewrap", "package.json"), @"""@bubblewrap/cli"": ""(\d+\.\d+\.\d+)""").Groups[1].Value;
        Assert.NotEqual("", version);
        Assert.Matches($@"""node_modules/@bubblewrap/cli"":\s*\{{\s*""version"":\s*""{Regex.Escape(version)}""", lockfile);
        Assert.DoesNotContain("\"hasInstallScript\"", lockfile);   // --ignore-scripts ließe es sonst still aus
    }

    /// <summary>Was <c>sign</c> herunterlädt, lädt <c>build</c> hoch; das fertige Artefakt heißt wie bisher.</summary>
    [Fact]
    public void Android_TheUnsignedArtifactReachesTheSignJob()
    {
        var jobs = Jobs(Android);
        static string Name(string body, string action) =>
            Regex.Match(body, $@"uses:\s*actions/{action}@[^\n]*\n\s+with:\n\s+name: (\S+)").Groups[1].Value;
        Assert.Contains("needs: build", jobs["sign"]);
        Assert.Equal("rct-android-unsigned", Name(jobs["build"], "upload-artifact"));
        Assert.Equal("rct-android-unsigned", Name(jobs["sign"], "download-artifact"));
        Assert.Equal("rct-android", Name(jobs["sign"], "upload-artifact"));
    }
}
