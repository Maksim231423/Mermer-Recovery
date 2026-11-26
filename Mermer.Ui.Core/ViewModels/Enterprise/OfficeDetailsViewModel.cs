using Mermer.Authorization.Services;
using Mermer.Data.Authorizers;
using Mermer.Data.Storage;
using Mermer.Enterprise.Models;
using Mermer.Mvvm.Services;
using Mermer.Mvvm.ViewModels;
using Mermer.Ui.Core.Helpers;
using MvvmCross.Core.Navigation;
using MvvmCross.Platform;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

#nullable disable
namespace Mermer.Ui.Core.ViewModels.Enterprise;

public class OfficeDetailsViewModel : DetailsViewModel<Office>
{
    private readonly ILoginService _loginService;
    private string[] _regionNames;
    private string[] _tagNames;

    public OfficeDetailsViewModel(
        IRepositoryWithFacets<Office> repository,
        IListAuthorizer<Office> authorizer,
        IMvxNavigationService navigationService,
        IUserInteractionService userInteractionService,
        ILoginService loginService = null)
        : base((IRepository<Office>)repository, authorizer, navigationService, userInteractionService)
    {
        if (loginService != null)
        {
            this._loginService = loginService;
        }
        else
        {
            try { this._loginService = Mvx.Resolve<ILoginService>(); } catch { }
        }
    }

    public virtual string[] RegionNames
    {
        get => this._regionNames;
        set => this.SetProperty<string[]>(ref this._regionNames, value, nameof(RegionNames));
    }

    public virtual string[] TagNames
    {
        get => this._tagNames;
        set => this.SetProperty<string[]>(ref this._tagNames, value, nameof(TagNames));
    }

    protected override Task PreLoad() => Task.WhenAll(base.PreLoad(), this.LoadFacetsAsync());

    protected override async Task PostLoad()
    {
        await base.PostLoad();

        if (this.Details == null)
            return;

        // Если открыт существующий офис — проверяем права доступа
        if (!string.IsNullOrEmpty(this.ItemId))
        {
            // 1. Проверка прав на чтение: если доступа нет — закрываем окно
            if (!AccountSecurityHelper.CanRead(this._loginService, this.Details.Id))
            {
                this.UserInteractionService.ShowMessage(
                    this["Access Denied"],
                    this["You do not have permission to view this office."]
                );
                await this.NavigationService.Close(this);
                return;
            }

            // 2. Проверка прав на редактирование: если нет Operate — переводим в Read-Only
            if (!AccountSecurityHelper.CanOperate(this._loginService, this.Details.Id))
            {
                this.HasSaveAccess = false;
            }
        }
        else
        {
            // Создавать новые офисы разрешено только администраторам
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

            // Защита от несанкционированного сохранения
            if (!string.IsNullOrEmpty(this.Details.Id))
            {
                if (!AccountSecurityHelper.CanOperate(this._loginService, this.Details.Id))
                {
                    throw new Exception("You do not have permission to modify this office.");
                }
            }
            else if (this._loginService?.Session != null && !this._loginService.Session.IsAdmin)
            {
                throw new Exception("Only administrators can create new offices.");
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
            var facets = await ((IRepositoryWithFacets<Office>)this.Repository).GetFacets("RegionNames", "TagNames");
            if (facets != null)
            {
                if (facets.ContainsKey("RegionNames") && facets["RegionNames"] != null)
                    this.RegionNames = facets["RegionNames"].Select(x => x.Key).ToArray();
                else
                    this.RegionNames = Array.Empty<string>();

                if (facets.ContainsKey("TagNames") && facets["TagNames"] != null)
                    this.TagNames = facets["TagNames"].Select(x => x.Key).ToArray();
                else
                    this.TagNames = Array.Empty<string>();
            }
        }
        catch
        {
            this.RegionNames = Array.Empty<string>();
            this.TagNames = Array.Empty<string>();
        }
    }
}