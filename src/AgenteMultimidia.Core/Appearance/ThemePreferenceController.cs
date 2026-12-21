using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Appearance;

public static class ThemePreferenceNames
{
    public const string Dark = "Escuro";
    public const string Light = "Claro";
    public const string System = "Sistema";

    public static readonly IReadOnlyList<string> All = [Dark, Light, System];

    public static string Normalize(string? value)
    {
        if (string.Equals(value?.Trim(), Light, StringComparison.OrdinalIgnoreCase))
        {
            return Light;
        }

        if (string.Equals(value?.Trim(), Dark, StringComparison.OrdinalIgnoreCase))
        {
            return Dark;
        }

        return System;
    }
}

/// <summary>
/// Gerencia o estado de aparência (Escuro, Claro e Sistema) para o switch da barra superior,
/// preservando a opção Sistema, sincronização com o tema efetivo do SO e persistência
/// serializada sem sobrescrever outras configurações do aplicativo.
/// </summary>
public sealed class ThemePreferenceController
{
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly object _stateGate = new();

    private string _selectedTheme = ThemePreferenceNames.System;
    private bool _systemIsDark = true;

    public string SelectedTheme
    {
        get { lock (_stateGate) { return _selectedTheme; } }
    }

    public bool IsSystemTheme
    {
        get { lock (_stateGate) { return _selectedTheme == ThemePreferenceNames.System; } }
    }

    public bool IsDarkTheme
    {
        get
        {
            lock (_stateGate)
            {
                return _selectedTheme switch
                {
                    ThemePreferenceNames.Dark => true,
                    ThemePreferenceNames.Light => false,
                    _ => _systemIsDark
                };
            }
        }
    }

    public string EffectiveTheme => IsDarkTheme ? ThemePreferenceNames.Dark : ThemePreferenceNames.Light;

    public void LoadFromSettings(string? persistedTheme, bool systemIsDark)
    {
        lock (_stateGate)
        {
            _systemIsDark = systemIsDark;
            _selectedTheme = ThemePreferenceNames.Normalize(persistedTheme);
        }
    }

    public bool SetTheme(string? themeName, bool currentSystemIsDark)
    {
        string normalized = ThemePreferenceNames.Normalize(themeName);
        lock (_stateGate)
        {
            bool previousDark = IsDarkThemeUnlocked();
            string previousTheme = _selectedTheme;
            _systemIsDark = currentSystemIsDark;
            _selectedTheme = normalized;
            return !string.Equals(previousTheme, _selectedTheme, StringComparison.Ordinal)
                || previousDark != IsDarkThemeUnlocked();
        }
    }

    /// <summary>
    /// Chamado pelo ToggleSwitch (Claro/Escuro): alterna explicitamente entre Claro e Escuro,
    /// saindo do modo Sistema caso esteja ativo.
    /// </summary>
    public bool SetDarkLightFromSwitch(bool isDark)
    {
        string target = isDark ? ThemePreferenceNames.Dark : ThemePreferenceNames.Light;
        lock (_stateGate)
        {
            if (string.Equals(_selectedTheme, target, StringComparison.Ordinal))
            {
                return false;
            }

            _selectedTheme = target;
            return true;
        }
    }

    /// <summary>
    /// Alterna o modo Sistema: ativa "Sistema" seguindo o SO atual, ou desativa fixando
    /// a aparência efetiva atual (Escuro ou Claro).
    /// </summary>
    public bool ToggleSystemTheme(bool currentSystemIsDark)
    {
        lock (_stateGate)
        {
            _systemIsDark = currentSystemIsDark;
            _selectedTheme = _selectedTheme == ThemePreferenceNames.System
                ? (currentSystemIsDark ? ThemePreferenceNames.Dark : ThemePreferenceNames.Light)
                : ThemePreferenceNames.System;
            return true;
        }
    }

    /// <summary>
    /// Atualiza o tema efetivo observado do SO (quando o usuário muda a aparência do macOS/Windows).
    /// Nunca altera a preferência "Sistema" nem grava no disco.
    /// </summary>
    public bool UpdateObservedSystemTheme(bool systemIsDark)
    {
        lock (_stateGate)
        {
            bool previousDark = IsDarkThemeUnlocked();
            _systemIsDark = systemIsDark;
            return _selectedTheme == ThemePreferenceNames.System && previousDark != IsDarkThemeUnlocked();
        }
    }

    /// <summary>
    /// Persiste apenas a preferência de tema atual preservando todas as demais configurações.
    /// Serializado para evitar corridas em alternâncias rápidas.
    /// </summary>
    public async Task PersistThemeAsync(ISettingsStore settingsStore, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string latestTheme = SelectedTheme;
            AppSettings current = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            current.Theme = latestTheme;
            await settingsStore.SaveAsync(current, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private bool IsDarkThemeUnlocked() => _selectedTheme switch
    {
        ThemePreferenceNames.Dark => true,
        ThemePreferenceNames.Light => false,
        _ => _systemIsDark
    };
}
