using System;
using System.Threading.Tasks;

namespace Mermer.Ui.Core.Services;

public interface IAppUpdateService
{
    Task<UpdateInfo> CheckForUpdatesAsync();
    Task<string> DownloadUpdateAsync(string downloadUrl, IProgress<double> progress = null);
    void LaunchUpdaterAndExit(string zipPath);
}