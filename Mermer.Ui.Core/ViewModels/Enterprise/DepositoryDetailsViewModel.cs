using MvvmCross.Core.Navigation;
using MvvmCross.Core.ViewModels;
using MvvmCross.Platform;
using Mermer.Authorization.Services;
using Mermer.Enterprise.Models;
using Mermer.Ui.Core.Helpers;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Enterprise;

public class DepositoryDetailsViewModel : DetailsViewModel<Depository>
{
    private readonly ILoginService _loginService;
    private string[] _tagNames;

    public DepositoryDetailsViewModel(
        IRepositoryWithFacets<Depository> depositoriesRepository,
        IListAuthorizer<Depository> authorizer,
        Reference<Office> officesReference,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        ILoginService loginService = null)
        : base((IRepository<Depository>)depositoriesRepository, authorizer, navigationService, userInteractionService)
    {
        this.Offices = officesReference;

        if (loginService != null)
        {
            this._loginService = loginService;
        }
        else
        {
            try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
        }
    }

    public Reference<Office> Offices { get; set; }

    public virtual string[] TagNames
    {
        get => this._tagNames;
        set => this.SetProperty<string[]>(ref this._tagNames, value, nameof(TagNames));
    }

    protected override Task PreLoad()
    {
        if (this.Offices != null)
        {
            this.Offices.Filter = o => !o.IsDisabled && AccountSecurityHelper.CanRead(this._loginService, o.Id);
        }

        return Task.WhenAll(base.PreLoad(), this.LoadFacetsAsync(), this.Offices.Initialize());
    }

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        if (this.Offices != null)
        {
            this.Offices.Filter = o => (!o.IsDisabled || o.Id == this.Details?.OfficeId) && AccountSecurityHelper.CanRead(this._loginService, o.Id);
            this.Offices.RaisePropertyChanged("List");
        }

        if (this.Details == null)
            return;

        // Проверка прав для существующей кассы
        if (!string.IsNullOrEmpty(this.ItemId))
        {
            if (!AccountSecurityHelper.CanRead(this._loginService, this.Details.Id))
            {
                this.UserInteractionService.ShowMessage(
                    this["Access Denied"],
                    this["You do not have permission to view this depository."]
                );
                await this.NavigationService.Close(this);
                return;
            }

            if (!AccountSecurityHelper.CanOperate(this._loginService, this.Details.Id))
            {
                this.HasSaveAccess = false;
            }
        }
        else
        {
            // Создание новых касс доступно только администраторам
            if (this._loginService?.Session != null && !this._loginService.Session.IsAdmin)
            {
                this.HasSaveAccess = false;
            }
        }
    }

    protected override async Task<bool> OnSaveAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(this.Details?.Name))
            {
                throw new Exception(this["Field '{0}' is required", this["Name"]]);
            }

            if (!string.IsNullOrEmpty(this.Details.Id))
            {
                if (!AccountSecurityHelper.CanOperate(this._loginService, this.Details.Id))
                {
                    throw new Exception("You do not have permission to modify this depository.");
                }
            }
            else if (this._loginService?.Session != null && !this._loginService.Session.IsAdmin)
            {
                throw new Exception("Only administrators can create new depositories.");
            }

            // Валидация привязки к офису
            if (!string.IsNullOrEmpty(this.Details.OfficeId) && !AccountSecurityHelper.CanRead(this._loginService, this.Details.OfficeId))
            {
                throw new Exception("You do not have permission to assign this depository to the selected office.");
            }
        }
        catch (Exception ex)
        {
            this.UserInteractionService.ShowExceptionMessage(ex);
            return false;
        }

        return await base.OnSaveAsync();
    }

    protected virtual async Task LoadFacetsAsync()
    {
        try
        {
            Dictionary<string, Dictionary<string, int>> facets = await ((IRepositoryWithFacets<Depository>)this.Repository).GetFacets("TagNames");
            if (facets != null && facets.ContainsKey("TagNames") && facets["TagNames"] != null)
            {
                this.TagNames = facets["TagNames"].Select(x => x.Key).ToArray();
            }
            else
            {
                this.TagNames = Array.Empty<string>();
            }
        }
        catch
        {
            this.TagNames = Array.Empty<string>();
        }
    }

    public ICommand SelectOfficeCommand => new MvxAsyncCommand(this.OnSelectOfficeAsync, () => !this.IsBusy && this.HasSaveAccess);

    private async Task OnSelectOfficeAsync()
    {
        if (this.Details == null) return;

        string selectedOfficeId = await this.NavigationService.Navigate<ListViewModel<Office>, string, string>(this.Details.OfficeId);
        if (!string.IsNullOrEmpty(selectedOfficeId) && AccountSecurityHelper.CanRead(this._loginService, selectedOfficeId))
        {
            this.Details.OfficeId = selectedOfficeId;
        }
    }
}