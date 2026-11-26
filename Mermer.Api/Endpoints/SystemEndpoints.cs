using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mermer.Api.Endpoints;

public static class SystemEndpoints
{
    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/system").WithTags("System");
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };

        // 1. Проверка версии
        group.MapGet("/version", async (CancellationToken ct) =>
        {
            var updatesDir = ResolveUpdatesDirectory();
            var versionFile = Path.Combine(updatesDir, "version.json");

            if (!File.Exists(versionFile))
            {
                return Results.Json(new
                {
                    Version = "1.0.0",
                    DownloadUrl = "/api/system/download-update",
                    Mandatory = false,
                    ReleaseNotes = "Initial release"
                }, jsonOptions);
            }

            var jsonText = await File.ReadAllTextAsync(versionFile, ct);
            return Results.Content(jsonText, "application/json");
        })
        .WithName("SystemGetVersion");

        // 2. Скачивание актуального архива и ротация старых
        group.MapGet("/download-update", () =>
        {
            var updatesDir = ResolveUpdatesDirectory();

            if (!Directory.Exists(updatesDir))
            {
                return Results.NotFound(new { Message = $"Directory not found: {updatesDir}" });
            }

            // Ротация архивов (оставляем 3 самых актуальных)
            CleanupOldArchives(updatesDir, maxKeepCount: 3);

            // Получаем самый актуальный zip-архив
            var latestArchive = GetOrderedArchives(updatesDir).FirstOrDefault();

            if (latestArchive == null)
            {
                Console.WriteLine($"[UPDATE ERROR] В папке {updatesDir} нет доступных zip-архивов.");
                return Results.NotFound(new { Message = "No update packages available on server." });
            }

            Console.WriteLine($"[UPDATE] Клиенту отправляется архив: {latestArchive.Name}");
            return Results.File(latestArchive.FullName, "application/zip", latestArchive.Name);
        })
        .WithName("SystemDownloadUpdate");

        return app;
    }

    private static string ResolveUpdatesDirectory()
    {
        var projectDir = Path.Combine(Directory.GetCurrentDirectory(), "updates");
        if (Directory.Exists(projectDir) && Directory.GetFiles(projectDir, "*.zip").Length > 0)
        {
            return projectDir;
        }

        var baseDir = Path.Combine(AppContext.BaseDirectory, "updates");
        if (Directory.Exists(baseDir) && Directory.GetFiles(baseDir, "*.zip").Length > 0)
        {
            return baseDir;
        }

        return Directory.Exists(projectDir) ? projectDir : baseDir;
    }

    private static IOrderedEnumerable<FileInfo> GetOrderedArchives(string directoryPath)
    {
        var dirInfo = new DirectoryInfo(directoryPath);

        return dirInfo.GetFiles("*.zip")
            .OrderByDescending(f => f.LastWriteTimeUtc > f.CreationTimeUtc ? f.LastWriteTimeUtc : f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static void CleanupOldArchives(string directoryPath, int maxKeepCount)
    {
        try
        {
            var zipFiles = GetOrderedArchives(directoryPath).ToList();

            if (zipFiles.Count > maxKeepCount)
            {
                var filesToDelete = zipFiles.Skip(maxKeepCount);
                foreach (var file in filesToDelete)
                {
                    try
                    {
                        Console.WriteLine($"[CLEANUP] Удаление устаревшего архива: {file.Name}");
                        file.Delete();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CLEANUP ERROR] Не удалось удалить {file.Name}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CLEANUP ERROR] Ошибка при ротации архивов: {ex.Message}");
        }
    }
}