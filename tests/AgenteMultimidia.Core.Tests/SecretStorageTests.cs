using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Persistence;
using AgenteMultimidia.Infrastructure.Projection;
using AgenteMultimidia.Infrastructure.Security;

namespace AgenteMultimidia.Core.Tests;

/// <summary>
/// Token e configurações: cofre do sistema, migração do texto puro e recuperação de arquivo corrompido.
/// Usa sempre um cofre em memória; nunca toca no Keychain da máquina.
/// </summary>
public sealed class SecretStorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lyricmind-secrets-{Guid.NewGuid():N}");
    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public SecretStorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task PlainTextToken_IsMovedToVault_AndReloadedFromIt()
    {
        await File.WriteAllTextAsync(SettingsPath, """{"holyricsToken":"segredo-123","groqApiKey":"gsk","theme":"Escuro"}""");
        MemoryVault vault = new();

        AppSettings loaded = await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync();
        AppSettings reopened = await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync();

        Assert.Equal("segredo-123", loaded.HolyricsToken);
        Assert.Equal("segredo-123", reopened.HolyricsToken);
        Assert.Equal("gsk", reopened.GroqApiKey);
        Assert.Equal("Escuro", reopened.Theme);
        Assert.Equal("segredo-123", vault.Items["HolyricsToken"]);
        string json = await File.ReadAllTextAsync(SettingsPath);
        Assert.DoesNotContain("segredo-123", json, StringComparison.Ordinal);
        Assert.DoesNotContain("gsk", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyFile_LosesOnlyItsMigratedCopyOfTheToken()
    {
        string legacy = Path.Combine(_dir, "legado.json");
        await File.WriteAllTextAsync(legacy, """{"holyricsToken":"segredo-123","theme":"Claro"}""");

        AppSettings loaded = await new JsonSettingsStore(SettingsPath, legacy, new MemoryVault()).LoadAsync();

        Assert.Equal("segredo-123", loaded.HolyricsToken);
        string json = await File.ReadAllTextAsync(legacy);
        Assert.DoesNotContain("segredo-123", json, StringComparison.Ordinal);
        Assert.Contains("Claro", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VaultWriteFailure_KeepsTokenInFileAndWarns()
    {
        MemoryVault vault = new() { FailWrites = true };
        JsonSettingsStore store = new(SettingsPath, vault: vault);
        await store.SaveAsync(new AppSettings { HolyricsToken = "segredo-123" });

        Assert.NotNull(store.LastWarning);
        Assert.Equal("segredo-123", (await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync()).HolyricsToken);
    }

    [Fact]
    public async Task UnreadableVault_DoesNotEraseTokenOnUnrelatedSave()
    {
        MemoryVault vault = new();
        await new JsonSettingsStore(SettingsPath, vault: vault).SaveAsync(new AppSettings { HolyricsToken = "segredo-123" });

        vault.FailReads = true;
        JsonSettingsStore denied = new(SettingsPath, vault: vault);
        Assert.Equal(string.Empty, (await denied.LoadAsync()).HolyricsToken);
        Assert.NotNull(denied.LastWarning);
        await denied.UpdateAsync(s => s.Theme = "Claro");

        vault.FailReads = false;
        AppSettings recovered = await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync();
        Assert.Equal("segredo-123", recovered.HolyricsToken);
        Assert.Equal("Claro", recovered.Theme);
    }

    [Fact]
    public async Task ClearingToken_RemovesItFromVault()
    {
        MemoryVault vault = new();
        JsonSettingsStore store = new(SettingsPath, vault: vault);
        await store.SaveAsync(new AppSettings { HolyricsToken = "segredo-123" });
        await store.UpdateAsync(s => s.HolyricsToken = string.Empty);

        Assert.Empty(vault.Items);
        Assert.Equal(string.Empty, (await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync()).HolyricsToken);
    }

    [Theory]
    [InlineData("{quebrado")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public async Task CorruptedSettings_AreBackedUp_AndTokenSurvivesInVault(string content)
    {
        MemoryVault vault = new();
        await new JsonSettingsStore(SettingsPath, vault: vault).SaveAsync(new AppSettings { HolyricsToken = "segredo-123" });
        await File.WriteAllTextAsync(SettingsPath, content);

        JsonSettingsStore store = new(SettingsPath, vault: vault);
        AppSettings settings = await store.LoadAsync();

        Assert.Equal("segredo-123", settings.HolyricsToken);
        Assert.NotNull(store.LastWarning);
        Assert.Equal(content, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(_dir, "*.corrompido-*"))));

        await store.UpdateAsync(s => s.Theme = "Claro");
        Assert.Equal("segredo-123", (await new JsonSettingsStore(SettingsPath, vault: vault).LoadAsync()).HolyricsToken);
    }

    /// <summary>
    /// Exercita a API real do macOS em um arquivo de Keychain descartável, sem tocar no Keychain de login.
    /// Só roda com LYRICMIND_TEST_KEYCHAIN apontando para um arquivo criado com <c>security create-keychain</c>.
    /// </summary>
    [Fact]
    public void MacKeychain_RoundTrip()
    {
        string? keychain = Environment.GetEnvironmentVariable("LYRICMIND_TEST_KEYCHAIN");
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(keychain))
        {
            return;
        }

        MacKeychainVault vault = new("LyricMind-Teste", keychain);
        Assert.Null(vault.Read("HolyricsToken"));
        vault.Write("HolyricsToken", "ação-1");
        Assert.Equal("ação-1", vault.Read("HolyricsToken"));
        vault.Write("HolyricsToken", "ação-2");
        Assert.Equal("ação-2", vault.Read("HolyricsToken"));
        vault.Delete("HolyricsToken");
        vault.Delete("HolyricsToken");
        Assert.Null(vault.Read("HolyricsToken"));
    }

    [Fact]
    public async Task ConcurrentUpdates_PreserveEveryField()
    {
        JsonSettingsStore store = new(SettingsPath);
        await store.SaveAsync(new AppSettings { GroqApiKey = "gsk" });

        await Task.WhenAll(
            Enumerable.Range(0, 20).SelectMany(_ => new Task[]
            {
                store.UpdateAsync(s => s.Theme = "Claro"),
                store.UpdateAsync(s => s.AuditLogRetentionDays = 7),
                store.UpdateAsync(s => s.HolyricsToken = "t")
            }));

        AppSettings final = await store.LoadAsync();
        Assert.Equal(("Claro", 7, "t", "gsk"), (final.Theme, final.AuditLogRetentionDays, final.HolyricsToken, final.GroqApiKey));
    }

    [Fact]
    public async Task FailedConnectionTest_KeepsAddressInUse()
    {
        using HttpClient http = new(new RefusingHandler());
        HolyricsClient client = new(http, "http://192.168.0.10:8091", "bom");

        HolyricsConnectionResult result = await client.TestAndConfigureAsync("http://192.168.0.99:8091", "ruim");

        Assert.False(result.Success);
        Assert.Equal("http://192.168.0.10:8091", client.NormalizedBaseUrl);
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("recusado");
    }

    private sealed class MemoryVault : ISecretVault
    {
        public Dictionary<string, string> Items { get; } = [];
        public bool FailReads { get; set; }
        public bool FailWrites { get; set; }
        public string DisplayName => "cofre de teste";

        public string? Read(string key) =>
            FailReads ? throw new SecretVaultException("leitura negada") : Items.GetValueOrDefault(key);

        public void Write(string key, string value)
        {
            if (FailWrites)
            {
                throw new SecretVaultException("gravação negada");
            }

            Items[key] = value;
        }

        public void Delete(string key) => Items.Remove(key);
    }
}
