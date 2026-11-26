using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Mermer.Services;
using Mermer.Ui.Core.Services;

namespace Mermer.Ui.Core.Pc.Services;

public class AppUpdateService : IAppUpdateService
{
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;

    // Принимаем IConfigurator (родной для Mermer) вместо Microsoft.Extensions.Configuration.IConfiguration
    public AppUpdateService(IConfigurator configurator = null)
    {
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // Дефолтный локальный адрес API, который сейчас слушает бэкенд
        _apiBaseUrl = "http://localhost:5050";
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync()
    {
        try
        {
            var url = $"{_apiBaseUrl}/api/system/version";
            var response = await _httpClient.GetAsync(url).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<UpdateInfo>(json, options);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<string> DownloadUpdateAsync(string downloadUrl, IProgress<double> progress = null)
    {
        string fullUrl = downloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? downloadUrl
            : $"{_apiBaseUrl}/{downloadUrl.TrimStart('/')}";

        // Выделенная папка для обновлений Mermer
        string updatesDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Mermer",
            "Updates");

        if (!Directory.Exists(updatesDirectory))
        {
            Directory.CreateDirectory(updatesDirectory);
        }

        // Очищаем старые недокачанные архивы перед новой загрузкой
        try
        {
            foreach (var oldFile in Directory.GetFiles(updatesDirectory, "*.zip"))
            {
                File.Delete(oldFile);
            }
        }
        catch { /* Игнорируем, если какой-то файл ещё занят */ }

        string targetZipPath = Path.Combine(updatesDirectory, $"Mermer_update_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

        using var response = await _httpClient.GetAsync(fullUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1L;

        using var contentStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var fileStream = new FileStream(targetZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

        var buffer = new byte[8192];
        long totalRead = 0;
        int read;

        while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            totalRead += read;

            if (totalBytes > 0 && progress != null)
            {
                progress.Report((double)totalRead / totalBytes * 100);
            }
        }

        return targetZipPath;
    }

    public void LaunchUpdaterAndExit(string zipPath)
    {
        if (Debugger.IsAttached)
        {
            MessageBox.Show(
                $"[DEBUG РЕЖИМ]\nФайл успешно скачан во временную папку:\n{zipPath}",
                "Отладка обновления",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            int currentPid = Process.GetCurrentProcess().Id;
            string appDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string updaterPath = Path.Combine(appDirectory, "Mermer.Updater.exe");
            string mainExeName = "Mermer.Ui.Pc.exe";

            if (!File.Exists(updaterPath))
            {
                MessageBox.Show($"Файл не найден:\n{updaterPath}", "Ошибка обновления", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string cleanZipPath = zipPath.Trim().TrimEnd('\\', '/');
            string arguments = $"{currentPid} \"{cleanZipPath}\" \"{appDirectory}\" \"{mainExeName}\"";

            var startInfo = new ProcessStartInfo
            {
                FileName = updaterPath,
                Arguments = arguments,
                WorkingDirectory = appDirectory,
                UseShellExecute = true // Используем оболочку Windows для обхода ограничений прав
            };

            Process.Start(startInfo);

            Application.Current.Dispatcher.Invoke(() =>
            {
                Application.Current.Shutdown();
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Сбой при запуске апдейтера:\n{ex.Message}\n\n{ex.StackTrace}", "Критическая ошибка обновления", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}