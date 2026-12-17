using Mermer.Activations.Models;
using Mermer.Activations.Services;
using Mermer.Licensing.Client.Services;
using Mermer.Ui.Core.Services;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Core.Couch.Activations.Services;

public class BinyatActivationService : IBinyatActivationService
{
    private const string ApplicationId = "55ddc105-8f48-4f78-b214-aea448d2a370";
    private const string ClientModuleId = "dc60017b-9b20-46ca-8b2e-646de9965a9e";
    private const string ServerModuleId = "9a953aa5-2fd9-418d-bcf7-fb5bd7d09553";
    private const string SyncModuleId = "6b1495a1-60aa-4420-9c30-94718c121c26";
    private const string LocalServerNodeId = "local-server-node";
    private const string DefaultApiAddress = "http://127.0.0.1:5050";

    private readonly IMachineIdProviderService _machineIdProviderService;

    private static readonly HttpClient _httpClient = new HttpClient(
        new HttpClientHandler { UseProxy = false, Proxy = null })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static string _cachedMachineId;
    private static CachedStatusSnapshot _cachedSnapshot;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public BinyatActivationService(
        IActivationService activationService,
        IMachineIdProviderService machineIdProviderService)
    {
        // activationService оставлен в конструкторе для совместимости с DI-регистрацией
        _machineIdProviderService = machineIdProviderService;
    }

    public void ResetCache()
    {
        _cachedSnapshot = null;
    }

    private async Task<string> GetCachedMachineIdAsync()
    {
        if (!string.IsNullOrEmpty(_cachedMachineId))
            return _cachedMachineId;

        _cachedMachineId = await _machineIdProviderService.GetUniqueIdAsync();
        return _cachedMachineId;
    }

    private static string GetApiBaseUrl()
    {
        string raw = null;
        try
        {
            using var regKey = Registry.CurrentUser.OpenSubKey(@"Software\MermerCS\Binyat_Postgres\ConnectionSettings");
            raw = regKey?.GetValue("ServiceAddress")?.ToString();
        }
        catch { }

        if (string.IsNullOrWhiteSpace(raw) || raw.Contains("8088"))
            raw = DefaultApiAddress;

        raw = raw.Trim().TrimEnd('/');
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "http://" + raw;
        }

        return raw;
    }

    // ==========================================
    // АКТИВАЦИЯ
    // ==========================================

    public async Task ActivateClientAsync(string licenseId, string note)
    {
        string machineId = await GetCachedMachineIdAsync();
        await PostLicenseActionAsync("/api/licensing/activate", new
        {
            licenseId = licenseId?.Trim(),
            machineId,
            applicationId = ApplicationId,
            note = EscapeTooLongNotes(note),
            applicationModuleIds = new[] { ClientModuleId }
        });
        ResetCache();
    }

    public async Task ActivateServerAsync(string licenseId, string note)
    {
        await PostLicenseActionAsync("/api/licensing/activate", new
        {
            licenseId = licenseId?.Trim(),
            machineId = LocalServerNodeId,
            applicationId = ApplicationId,
            note = EscapeTooLongNotes(note),
            applicationModuleIds = new[] { ServerModuleId }
        });
        ResetCache();
    }

    public async Task ActivateSynchronizerAsync(string licenseId, string note)
    {
        await PostLicenseActionAsync("/api/licensing/activate", new
        {
            licenseId = licenseId?.Trim(),
            machineId = LocalServerNodeId,
            applicationId = ApplicationId,
            note = EscapeTooLongNotes(note),
            applicationModuleIds = new[] { SyncModuleId }
        });
        ResetCache();
    }

    // ==========================================
    // РЕАКТИВАЦИЯ
    // ==========================================

    public async Task ReactivateClientAsync()
    {
        string machineId = await GetCachedMachineIdAsync();
        await PostLicenseActionAsync("/api/licensing/reactivate", new
        {
            machineId,
            applicationId = ApplicationId,
            applicationModuleIds = new[] { ClientModuleId }
        });
        ResetCache();
    }

    public async Task ReactivateServerAsync()
    {
        await PostLicenseActionAsync("/api/licensing/reactivate", new
        {
            machineId = LocalServerNodeId,
            applicationId = ApplicationId,
            applicationModuleIds = new[] { ServerModuleId }
        });
        ResetCache();
    }

    public async Task ReactivateSynchronizerAsync()
    {
        await PostLicenseActionAsync("/api/licensing/reactivate", new
        {
            machineId = LocalServerNodeId,
            applicationId = ApplicationId,
            applicationModuleIds = new[] { SyncModuleId }
        });
        ResetCache();
    }

    // ==========================================
    // ТОЧЕЧНАЯ ДЕАКТИВАЦИЯ
    // ==========================================

    public async Task DeactivateClientAsync()
    {
        string machineId = await GetCachedMachineIdAsync();
        await PostLicenseActionAsync("/api/licensing/deactivate", new
        {
            machineId,
            applicationModuleIds = new[] { ClientModuleId }
        });
        ResetCache();
    }

    public async Task DeactivateServerAsync()
    {
        await PostLicenseActionAsync("/api/licensing/deactivate", new
        {
            machineId = LocalServerNodeId,
            applicationModuleIds = new[] { ServerModuleId }
        });
        ResetCache();
    }

    public async Task DeactivateSynchronizerAsync()
    {
        await PostLicenseActionAsync("/api/licensing/deactivate", new
        {
            machineId = LocalServerNodeId,
            applicationModuleIds = new[] { SyncModuleId }
        });
        ResetCache();
    }

    // ==========================================
    // ПОЛУЧЕНИЕ СТАТУСА ИЗ POSTGRES ЧЕРЕЗ API
    // ==========================================

    public async Task<ActivationStatus> GetClientActiveDatesAsync()
    {
        string machineId = await GetCachedMachineIdAsync();
        var snap = await FetchStatusSnapshotAsync(machineId);
        return snap.Client;
    }

    public async Task<ActivationStatus> GetServerActiveDatesAsync()
    {
        string machineId = await GetCachedMachineIdAsync();
        var snap = await FetchStatusSnapshotAsync(machineId);
        return snap.Server;
    }

    public async Task<ActivationStatus> GetSynchronizerActiveDatesAsync()
    {
        string machineId = await GetCachedMachineIdAsync();
        var snap = await FetchStatusSnapshotAsync(machineId);
        return snap.Sync;
    }

    public async Task<ActivationStatus> GetActiveDatesAsync(string machineId, string applicationId, string applicationModuleId)
    {
        var effectiveMachineId = string.IsNullOrWhiteSpace(machineId) ||
                                 string.Equals(machineId, LocalServerNodeId, StringComparison.OrdinalIgnoreCase)
            ? await GetCachedMachineIdAsync()
            : machineId;

        var snap = await FetchStatusSnapshotAsync(effectiveMachineId);

        if (string.Equals(applicationModuleId, ClientModuleId, StringComparison.OrdinalIgnoreCase))
            return snap.Client;
        if (string.Equals(applicationModuleId, ServerModuleId, StringComparison.OrdinalIgnoreCase))
            return snap.Server;
        if (string.Equals(applicationModuleId, SyncModuleId, StringComparison.OrdinalIgnoreCase))
            return snap.Sync;

        return new ActivationStatus { IsActive = false, ActiveDates = new List<ActiveDate>() };
    }

    // ==========================================
    // ВАЛИДАЦИЯ
    // ==========================================

    public async Task ValidateClientActivationAsync()
    {
        var status = await GetClientActiveDatesAsync();
        if (status == null || !status.IsActive)
            throw new InvalidOperationException("Client license is not active or has expired.");
    }

    public async Task ValidateServerActivationAsync()
    {
        var status = await GetServerActiveDatesAsync();
        if (status == null || !status.IsActive)
            throw new InvalidOperationException("Server license is not active or has expired.");
    }

    public async Task ValidateSynchronizerActivationAsync()
    {
        var status = await GetSynchronizerActiveDatesAsync();
        if (status == null || !status.IsActive)
            throw new InvalidOperationException("Cloud synchronization license is not active or has expired.");
    }

    // ==========================================
    // HTTP-ХЕЛПЕРЫ
    // ==========================================

    private static async Task PostLicenseActionAsync(string relativePath, object payload)
    {
        var url = $"{GetApiBaseUrl()}{relativePath}";
        var json = JsonConvert.SerializeObject(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(url, content);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            var clean = string.IsNullOrWhiteSpace(body)
                ? $"Server returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."
                : body.Trim(' ', '"', '\r', '\n');
            throw new InvalidOperationException(clean);
        }
    }

    private static async Task<CachedStatusSnapshot> FetchStatusSnapshotAsync(string machineId)
    {
        var apiBaseUrl = GetApiBaseUrl();
        var cached = _cachedSnapshot;
        if (cached != null &&
            string.Equals(cached.ApiBaseUrl, apiBaseUrl, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(cached.MachineId, machineId, StringComparison.OrdinalIgnoreCase) &&
            DateTime.UtcNow - cached.FetchedAtUtc < CacheTtl)
        {
            return cached;
        }

        try
        {
            var url = $"{apiBaseUrl}/api/licensing/status?machineId={Uri.EscapeDataString(machineId ?? string.Empty)}";
            using var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                return CachedStatusSnapshot.Empty(apiBaseUrl, machineId);
            }

            var body = await response.Content.ReadAsStringAsync();
            var root = JObject.Parse(body);

            var snap = new CachedStatusSnapshot
            {
                ApiBaseUrl = apiBaseUrl,
                MachineId = machineId,
                FetchedAtUtc = DateTime.UtcNow,
                Client = BuildStatus(root, "isClientActive", "clientActiveDates"),
                Server = BuildStatus(root, "isServerActive", "serverActiveDates"),
                Sync = BuildStatus(root, "isSyncActive", "syncActiveDates")
            };

            _cachedSnapshot = snap;
            return snap;
        }
        catch
        {
            return CachedStatusSnapshot.Empty(apiBaseUrl, machineId);
        }
    }

    private static ActivationStatus BuildStatus(JObject root, string activeProp, string datesProp)
    {
        bool isActive = root.Value<bool?>(activeProp) ?? false;
        var dates = new List<ActiveDate>();

        if (root[datesProp] is JArray arr)
        {
            foreach (var item in arr.OfType<JObject>())
            {
                var from = item.Value<DateTime?>("dateValidFrom") ?? DateTime.UtcNow;
                var till = item.Value<DateTime?>("dateValidTill");
                dates.Add(new ActiveDate
                {
                    DateValidFrom = from,
                    DateValidTill = till
                });
            }
        }

        return new ActivationStatus
        {
            IsActive = isActive,
            ActiveDates = dates
        };
    }

    private static string EscapeTooLongNotes(string note)
    {
        if (!string.IsNullOrEmpty(note) && note.Length > 15)
            return note.Substring(0, 15);
        return note ?? string.Empty;
    }

    private sealed class CachedStatusSnapshot
    {
        public string ApiBaseUrl { get; set; }
        public string MachineId { get; set; }
        public DateTime FetchedAtUtc { get; set; }
        public ActivationStatus Client { get; set; }
        public ActivationStatus Server { get; set; }
        public ActivationStatus Sync { get; set; }

        public static CachedStatusSnapshot Empty(string apiBaseUrl, string machineId) => new CachedStatusSnapshot
        {
            ApiBaseUrl = apiBaseUrl,
            MachineId = machineId,
            FetchedAtUtc = DateTime.MinValue,
            Client = new ActivationStatus { IsActive = false, ActiveDates = new List<ActiveDate>() },
            Server = new ActivationStatus { IsActive = false, ActiveDates = new List<ActiveDate>() },
            Sync = new ActivationStatus { IsActive = false, ActiveDates = new List<ActiveDate>() }
        };
    }
}