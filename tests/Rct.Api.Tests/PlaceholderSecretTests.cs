using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Rct.Api.Services;
using Xunit;

namespace Rct.Api.Tests;

/// <summary>Mit einem Schlüssel aus den öffentlichen Beispielen startet die API nur in der Entwicklung (braucht keine Datenbank).</summary>
public class PlaceholderSecretTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Rct.Api";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private static string Require(string? key, string environment) => PlaceholderSecrets.RequireJwtKey(Config(("Jwt:Key", key)), new Env(environment));

    private static string FromRepo(string pattern, params string[] path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "compose.yml"))) dir = dir.Parent;
        var match = Regex.Match(File.ReadAllText(Path.Combine([dir!.FullName, .. path])), pattern, RegexOptions.Multiline);
        Assert.True(match.Success);
        return match.Groups[1].Value;
    }

    [Fact]
    public void TheKeysFromTheExampleFiles_WorkOnlyInDevelopment()
    {
        foreach (var key in new[]
                 {
                     FromRepo("^JWT_KEY=(.+)$", ".env.example"),
                     FromRepo("\"Key\": \"([^\"]+)\"", "src", "api", "Rct.Api", "appsettings.Development.json"),
                     "<at-least-32-bytes-of-random-text-here>",
                 })
        {
            Assert.Throws<InvalidOperationException>(() => Require(key, "Production"));
            Assert.Throws<InvalidOperationException>(() => Require(key, "Staging"));
            Assert.Equal(key, Require(key, "Development"));
        }
    }

    [Fact]
    public void ARandomKeyWorks_AMissingOrShortOneNever()
    {
        var random = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
        Assert.Equal(random, Require(random, "Production"));
        foreach (var environment in new[] { "Production", "Development" })
        {
            Assert.Throws<InvalidOperationException>(() => Require(null, environment));
            Assert.Throws<InvalidOperationException>(() => Require("", environment));
            Assert.Throws<InvalidOperationException>(() => Require(new string('x', 31), environment));
        }
    }

    [Fact]
    public void ThePlaceholderForTheSharedSecret_LeavesRookHubOff()
    {
        IConfiguration With(string secret) => Config(("RookHub:BaseUrl", "https://rookhub.example.org"), ("RookHub:SharedSecret", secret));
        Assert.Null(RookHubOptions.Load(With("CHANGE_ME_to_a_random_string_of_32_chars")));
        Assert.NotNull(RookHubOptions.Load(With(TestDb.Secret)));
    }
}
