namespace ILD.Core.Services.RunHosts;

public static class SettingsReadLimit
{
    /// <summary>The most a CLI's settings file may hold; a larger one is not read.</summary>
    public const int MaxBytes = 1024 * 1024;
}
