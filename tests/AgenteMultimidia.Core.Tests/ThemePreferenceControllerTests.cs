using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Appearance;
using AgenteMultimidia.Core.Models;
using AgenteMultimidia.Infrastructure.Persistence;
using Xunit;

namespace AgenteMultimidia.Core.Tests;

public sealed class ThemePreferenceControllerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsFile;

    public ThemePreferenceControllerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lyricmind-theme-tests-{Guid.NewGuid():N}");
        _settingsFile = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Limpeza best-effort.
        }
    }

    [Fact]
    public void Switch_TogglesBetweenDarkAndLightImmediately_AndIsIdempotent()
    {
        ThemePreferenceController controller = new();
        // Padrão inicial segue o sistema operacional
        Assert.Equal(ThemePreferenceNames.System, controller.SelectedTheme);
        Assert.True(controller.IsSystemTheme);

        // Sistema -> Claro via switch
        Assert.True(controller.SetDarkLightFromSwitch(isDark: false));
        Assert.Equal(ThemePreferenceNames.Light, controller.SelectedTheme);
        Assert.False(controller.IsDarkTheme);
        Assert.False(controller.IsSystemTheme);
        Assert.Equal(ThemePreferenceNames.Light, controller.EffectiveTheme);

        // Idempotente no mesmo valor
        Assert.False(controller.SetDarkLightFromSwitch(isDark: false));

        // Claro -> Escuro
        Assert.True(controller.SetDarkLightFromSwitch(isDark: true));
        Assert.Equal(ThemePreferenceNames.Dark, controller.SelectedTheme);
        Assert.True(controller.IsDarkTheme);
        Assert.False(controller.IsSystemTheme);
        Assert.Equal(ThemePreferenceNames.Dark, controller.EffectiveTheme);
    }

    [Fact]
    public void SystemTheme_FollowsOsThemeLive_AndSwitchOrToggleExitsSystemCleanly()
    {
        ThemePreferenceController controller = new();
        controller.LoadFromSettings(ThemePreferenceNames.Dark, systemIsDark: false);

        // Ativa "Sistema" com SO em modo Claro
        Assert.True(controller.ToggleSystemTheme(currentSystemIsDark: false));
        Assert.Equal(ThemePreferenceNames.System, controller.SelectedTheme);
        Assert.True(controller.IsSystemTheme);
        Assert.False(controller.IsDarkTheme);
        Assert.Equal(ThemePreferenceNames.Light, controller.EffectiveTheme);

        // SO muda ao vivo para Escuro -> switch acompanha sem sair de "Sistema"
        Assert.True(controller.UpdateObservedSystemTheme(systemIsDark: true));
        Assert.Equal(ThemePreferenceNames.System, controller.SelectedTheme);
        Assert.True(controller.IsSystemTheme);
        Assert.True(controller.IsDarkTheme);
        Assert.Equal(ThemePreferenceNames.Dark, controller.EffectiveTheme);

        // Usar o switch Claro/Escuro enquanto "Sistema" está ativo sai de "Sistema" imediatamente
        Assert.True(controller.SetDarkLightFromSwitch(isDark: false));
        Assert.Equal(ThemePreferenceNames.Light, controller.SelectedTheme);
        Assert.False(controller.IsSystemTheme);
        Assert.False(controller.IsDarkTheme);

        // Mudança do SO não altera tema explícito
        Assert.False(controller.UpdateObservedSystemTheme(systemIsDark: true));
        Assert.Equal(ThemePreferenceNames.Light, controller.SelectedTheme);
        Assert.False(controller.IsDarkTheme);

        // Reativa "Sistema" (SO Escuro) e clica em "Sistema" novamente para fixar Escuro
        Assert.True(controller.ToggleSystemTheme(currentSystemIsDark: true));
        Assert.True(controller.IsSystemTheme);
        Assert.True(controller.ToggleSystemTheme(currentSystemIsDark: true));
        Assert.False(controller.IsSystemTheme);
        Assert.Equal(ThemePreferenceNames.Dark, controller.SelectedTheme);
    }

    [Fact]
    public async Task Persistence_RoundTripsLightDarkAndSystem_WithoutClobberingOtherSettings()
    {
        JsonSettingsStore store = new(_settingsFile);
        await store.SaveAsync(new AppSettings
        {
            HolyricsBaseUrl = "http://127.0.0.1:8091",
            DefaultBibleVersion = "NVI",
            AudioDeviceName = "Microfone Sintético",
            StartInShadowMode = true,
            Theme = ThemePreferenceNames.Dark,
            EnableAuditLogging = true,
            AuditLogRetentionDays = 45,
            ActiveEventId = "2026-12-20_culto-sintetico",
            ActiveEventName = "Culto Sintético"
        });

        ThemePreferenceController controller = new();
        AppSettings initial = await store.LoadAsync();
        controller.LoadFromSettings(initial.Theme, systemIsDark: false);
        Assert.Equal(ThemePreferenceNames.Dark, controller.SelectedTheme);

        // 1. Troca para Claro e persiste
        controller.SetDarkLightFromSwitch(isDark: false);
        await controller.PersistThemeAsync(store);

        AppSettings afterLight = await store.LoadAsync();
        Assert.Equal(ThemePreferenceNames.Light, afterLight.Theme);
        Assert.Equal("http://127.0.0.1:8091", afterLight.HolyricsBaseUrl);
        Assert.Equal("NVI", afterLight.DefaultBibleVersion);
        Assert.Equal("Microfone Sintético", afterLight.AudioDeviceName);
        Assert.True(afterLight.EnableAuditLogging);
        Assert.Equal(45, afterLight.AuditLogRetentionDays);
        Assert.Equal("2026-12-20_culto-sintetico", afterLight.ActiveEventId);

        // 2. Troca para Sistema e persiste
        controller.ToggleSystemTheme(currentSystemIsDark: false);
        await controller.PersistThemeAsync(store);

        // 3. Simula reabertura do aplicativo com SO em Claro e depois em Escuro
        AppSettings reloaded = await store.LoadAsync();
        Assert.Equal(ThemePreferenceNames.System, reloaded.Theme);

        ThemePreferenceController restartedLightOs = new();
        restartedLightOs.LoadFromSettings(reloaded.Theme, systemIsDark: false);
        Assert.True(restartedLightOs.IsSystemTheme);
        Assert.False(restartedLightOs.IsDarkTheme);

        ThemePreferenceController restartedDarkOs = new();
        restartedDarkOs.LoadFromSettings(reloaded.Theme, systemIsDark: true);
        Assert.True(restartedDarkOs.IsSystemTheme);
        Assert.True(restartedDarkOs.IsDarkTheme);
    }

    [Fact]
    public async Task Persistence_RapidConcurrentToggles_PersistFinalThemeSafely()
    {
        JsonSettingsStore store = new(_settingsFile);
        ThemePreferenceController controller = new();

        controller.SetDarkLightFromSwitch(isDark: false);
        Task p1 = controller.PersistThemeAsync(store);
        controller.SetDarkLightFromSwitch(isDark: true);
        Task p2 = controller.PersistThemeAsync(store);
        controller.ToggleSystemTheme(currentSystemIsDark: true);
        Task p3 = controller.PersistThemeAsync(store);

        await Task.WhenAll(p1, p2, p3);

        AppSettings finalSettings = await store.LoadAsync();
        Assert.Equal(ThemePreferenceNames.System, finalSettings.Theme);
    }

    [Theory]
    [InlineData(null, "Sistema")]
    [InlineData("", "Sistema")]
    [InlineData("Desconhecido", "Sistema")]
    [InlineData(" claro ", "Claro")]
    [InlineData("SISTEMA", "Sistema")]
    [InlineData("Escuro", "Escuro")]
    public void Normalize_HandlesLegacyCaseAndUnknownValues(string? raw, string expected)
    {
        Assert.Equal(expected, ThemePreferenceNames.Normalize(raw));
    }
}
