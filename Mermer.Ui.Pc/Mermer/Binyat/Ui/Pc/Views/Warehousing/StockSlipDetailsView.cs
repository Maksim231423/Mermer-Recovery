using MvvmCross.Wpf.Views;
using Mermer.Ui.Core.ViewModels.Warehousing;
using System.Windows.Input;
using System;
using System.Windows;

namespace Mermer.Ui.Pc.Views.Warehousing;

public partial class StockSlipDetailsView : MvxWpfView
{
    private StockSlipDetailsViewModel _subscribedVm;

    public StockSlipDetailsView()
    {
        InitializeComponent();
        this.DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedVm != null)
        {
            _subscribedVm.RefreshSummaryRequested -= OnRefreshSummaryRequested;
        }

        _subscribedVm = DataContext as StockSlipDetailsViewModel;

        if (_subscribedVm != null)
        {
            _subscribedVm.RefreshSummaryRequested += OnRefreshSummaryRequested;
        }
    }

    private void OnRefreshSummaryRequested()
    {
        // Выполняем асинхронный вызов в UI-потоке, чтобы DevExpress успел применить значения строк
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // LinesGrid — имя таблицы из StockSlipDetailsView.xaml
            LinesGrid?.UpdateTotalSummary();
        }));
    }

    private void DetectShortCut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!(DataContext is StockSlipDetailsViewModel dataContext))
            return;

        switch (e.Key)
        {
            case Key.Insert:
                dataContext.SelectedLinePlusOneCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                dataContext.SelectedLineMinusOneCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F3:
                FirstFocus.Focus();
                e.Handled = true;
                break;
        }
    }
}