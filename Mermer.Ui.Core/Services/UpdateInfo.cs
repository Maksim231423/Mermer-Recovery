using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Mermer.Ui.Core.Services;

public class UpdateInfo
{
    public string Version { get; set; }
    public string DownloadUrl { get; set; }
    public bool Mandatory { get; set; }
    public string ReleaseNotes { get; set; }
}
