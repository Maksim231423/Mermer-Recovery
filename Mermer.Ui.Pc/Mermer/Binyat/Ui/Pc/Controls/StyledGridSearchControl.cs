using DevExpress.Xpf.Editors;
using DevExpress.Xpf.Grid;

namespace Mermer.Ui.Pc.Controls;

public partial class StyledGridSearchControl : GridSearchControl
{
    public StyledGridSearchControl()
    {
        InitializeComponent();
        ShowMRUButton = false;
    }
}