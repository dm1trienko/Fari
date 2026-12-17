using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Fari;

internal interface IUserRegistry
{
    bool Exists(string key);
    string? Get(string key, string name);
    void Set(string key, string name, string value);
    void Delete(string key, string name);
    void DeleteEmpty(string key);
}

[SupportedOSPlatform("windows")]
internal sealed class UserRegistry : IUserRegistry
{
    public bool Exists(string key)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(key);
        return entry != null;
    }

    public string? Get(string key, string name)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(key);
        return entry?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
    }

    public void Set(string key, string name, string value)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(key);
        entry.SetValue(name, value, RegistryValueKind.String);
    }

    public void Delete(string key, string name)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(key, true);
        entry?.DeleteValue(name, false);
    }

    public void DeleteEmpty(string key)
    {
        using (var entry = Registry.CurrentUser.OpenSubKey(key))
            if (entry == null || entry.SubKeyCount != 0 || entry.ValueCount != 0) return;
        Registry.CurrentUser.DeleteSubKey(key, false);
    }
}

internal static class UserRegistration
{
    internal const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string Scheme = @"Software\Classes\fari";
    internal const string Command = Scheme + @"\shell\open\command";
    private const string Description = "URL:Fari";
    private const string Marker = "URL Protocol";

    private const string Receipts = @"Software\Fari\Registrations";
    private const string RunName = "Fari";

    internal static IReadOnlyList<string> Apply(AutomationSettings previous, AutomationSettings current,
        string? executable, IUserRegistry? registry) => Reconcile(previous, current, executable, registry, false);

    // Updating or moving a portable installation must not resurrect a disabled
    // startup item, take over a foreign protocol, or create registrations.
    internal static IReadOnlyList<string> Refresh(AutomationSettings settings, string? executable, IUserRegistry registry)
        => Reconcile(settings, settings, executable, registry, true);

    private static IReadOnlyList<string> Reconcile(AutomationSettings previous, AutomationSettings current,
        string? executable, IUserRegistry? registry, bool refresh)
    {
        var errors = new List<string>();
        void Update(bool protocol, bool enabled, bool before, Action rollback)
        {
            if (refresh ? !enabled : before == enabled) return;
            try
            {
                if (registry == null || string.IsNullOrWhiteSpace(executable) ||
                    executable.Any(c => c == '"' || char.IsControl(c)) ||
                    !executable.EndsWith(@"\Fari.exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Для регистрации запусти Fari.exe в Windows.");
                Change(registry, protocol, enabled, executable, refresh);
            }
            catch (Exception ex) when (IsError(ex))
            {
                if (!refresh) rollback();
                errors.Add(ex is InvalidOperationException ? ex.Message : "Windows не разрешила изменить настройки запуска.");
            }
        }

        Update(false, current.LaunchAtLogin, previous.LaunchAtLogin, () => current.LaunchAtLogin = previous.LaunchAtLogin);
        Update(true, current.RegisterProtocol, previous.RegisterProtocol, () => current.RegisterProtocol = previous.RegisterProtocol);
        return errors;
    }

    private static bool IsError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or System.Security.SecurityException or ArgumentException;
    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Change(IUserRegistry registry, bool protocol, bool enabled, string executable, bool refresh)
    {
        string key = protocol ? Command : Run;
        string name = protocol ? "" : RunName;
        string receipt = protocol ? "Protocol" : "Login";
        string suffix = protocol ? " \"%1\"" : " --background";
        var desired = $"\"{executable}\"" + suffix;
        var existing = registry.Get(key, name);
        var previous = registry.Get(Receipts, receipt);
        bool ours = existing != null && Equal(existing, previous) &&
            existing.EndsWith("\\Fari.exe\"" + suffix, StringComparison.OrdinalIgnoreCase);
        bool same = Equal(existing, desired);
        bool present = existing != null || (protocol && registry.Exists(Scheme));
        if (refresh)
        {
            if (same || previous == null) return;
            if (!ours || (protocol && (registry.Get(Scheme, Marker) != "" || registry.Get(Scheme, "") != Description)))
                throw new InvalidOperationException(protocol
                    ? "Обработчик fari:// изменен вне Fari. Проверь настройки ссылок."
                    : "Автозапуск изменен вне Fari. Проверь настройки запуска.");
        }
        else if (!same && !ours && present)
        {
            if (!enabled) return;
            throw new InvalidOperationException(protocol
                ? "Ссылки fari:// уже открывает другое приложение."
                : "В автозапуске уже есть другая версия Fari.");
        }
        if (!protocol && enabled && desired.Length > 260)
            throw new InvalidOperationException("Путь к Fari слишком длинный для автозапуска.");

        // Record old values before making the first change. If a later write
        // is denied, undo only values that still match our own attempted edit.
        var applied = new Stack<(string Key, string Name, string? Old, string? New)>();
        void Write(string path, string field, string? value)
        {
            string? old = registry.Get(path, field);
            if (old == value) return;
            if (value == null) registry.Delete(path, field);
            else registry.Set(path, field, value);
            applied.Push((path, field, old, value));
        }
        try
        {
            if (enabled)
            {
                Write(key, name, desired);
                if (protocol && !refresh)
                {
                    Write(Scheme, "", Description);
                    Write(Scheme, Marker, "");
                }
                Write(Receipts, receipt, desired);
            }
            else
            {
                if (protocol && existing != null)
                {
                    if (registry.Get(Scheme, Marker) == "") Write(Scheme, Marker, null);
                    if (registry.Get(Scheme, "") == Description) Write(Scheme, "", null);
                }
                Write(key, name, null);
                Write(Receipts, receipt, null);
            }
        }
        catch (Exception ex) when (IsError(ex))
        {
            while (applied.TryPop(out var change))
                try
                {
                    if (registry.Get(change.Key, change.Name) != change.New) continue;
                    if (change.Old == null) registry.Delete(change.Key, change.Name);
                    else registry.Set(change.Key, change.Name, change.Old);
                }
                catch (Exception undo) when (IsError(undo)) { }
            CleanEmpty(registry, protocol);
            throw;
        }
        if (!enabled) CleanEmpty(registry, protocol);
    }

    private static void CleanEmpty(IUserRegistry registry, bool protocol)
    {
        try
        {
            registry.DeleteEmpty(Receipts);
            if (protocol)
                foreach (var key in new[] { Command, Scheme + @"\shell\open", Scheme + @"\shell", Scheme })
                    registry.DeleteEmpty(key);
        }
        catch (Exception ex) when (IsError(ex)) { /* Empty keys carry no registration. */ }
    }
}
