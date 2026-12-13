using System;

namespace Mermer.Api.Services;

public class SyncOptions
{
    public const string SectionName = "Sync";

    /// <summary>
    /// "Edge" — локальный сервер/касса. "Cloud" — центральный VDS.
    /// </summary>
    public string Role { get; set; } = "Edge";

    /// <summary>
    /// Если false — программа работает автономно без фоновой отправки на VDS.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Адрес центрального сервера VDS (например, http://IP_VDS:5050).
    /// </summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>
    /// Интервал фонового опроса VDS (в секундах).
    /// </summary>
    public int SyncIntervalSeconds { get; set; } = 30;

    public bool IsCloud => string.Equals(Role, "Cloud", StringComparison.OrdinalIgnoreCase);
    public bool IsEdge => !IsCloud;
}