using Clayzor.Lib.Web.Controls.Components.Presence;
using Kesco.App.Web.Users.Services;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.Controls.Services;
using Clayzor.Lib.Web.DBSelect.Persons;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;
using MudBlazor;

namespace Kesco.App.Web.Users.Components.Pages;

/// <summary>Редактор дополнительных сведений одной записи, изолированный по ключу маршрута.</summary>
public partial class EmployeeFieldsEditor
{
    /// <summary>Идентификатор сотрудника.</summary>
    [Parameter] public int EmployeeId { get; set; }
    /// <summary>Контекст возврата результата.</summary>
    [Parameter] public string? ReturnId { get; set; }
    [Inject] private DbManager Db { get; set; } = null!;
    [Inject(Key = "DS_doc")] private DbManager Documents { get; set; } = null!;
    [Inject] private PersonSelectDataSource Persons { get; set; } = null!;
    [Inject] private EmployeeAccount Accounts { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    [Inject] private IConfiguration Config { get; set; } = null!;
    [Inject] private ClayFormWindowService Windows { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private TimeProvider Clock { get; set; } = null!;

    [Inject] private IDialogService Dialogs { get; set; } = null!;
    [Inject] private UsersCircuit Circuit { get; set; } = null!;
    private ClayPresenceTarget? _presence;

    private static readonly string[] Statuses = ["Работает", "Длительно отсутствует", "Гость персональный",
        "Уволен", "Гость по гостевой карточке", "Арендатор", "Посторонний"];
    private static readonly string[] Languages = ["ru", "en", "fr", "de"];
    private readonly ClayToolbarButtonOptions _ok = new()
    {
        Text = "ОК", Title = "Сохранить и закрыть", Icon = Icons.Material.Filled.Check,
        Color = Color.Primary, Variant = Variant.Filled
    };
    private readonly ClayToolbarButtonOptions _apply = new()
    {
        Text = "Применить", Title = "Сохранить без закрытия", Icon = Icons.Material.Filled.Save
    };
    private readonly ClayToolbarButtonOptions _refresh = new() { Text = "Обновить", Icon = Icons.Material.Filled.Refresh };
    private readonly ClayToolbarButtonOptions _cancel = new() { Text = "Отмена", Icon = Icons.Material.Filled.Close };
    private readonly ClayToolbarButtonOptions _receipt = new() { Text = "Оборудование", Icon = Icons.Material.Filled.Build };
    private readonly ClayToolbarButtonOptions _photos = new() { Text = "Фотографии", Icon = Icons.Material.Filled.Photo };
    private readonly ClayToolbarButtonOptions _unlock = new() { Text = "Разблокировать", Icon = Icons.Material.Filled.LockOpen };
    private readonly ClayFormHelp _help = new("Users/userExtFields.aspx");
    private readonly ClayDropDownListOptions _statusOptions = new() { LabelPlacement = ClayLabelPlacement.Left, Label = "Состояние" };
    private readonly ClayDropDownListOptions _languageOptions = new() { LabelPlacement = ClayLabelPlacement.Left, Label = "Язык" };
    private readonly ClaySelectOptions _organizationOptions = new() { LabelPlacement = ClayLabelPlacement.Left, Label = "Организация заказчик" };
    private PersonLookup? _organization;
    private bool _initial = true;
    private string CountryCaption => string.IsNullOrWhiteSpace(_passport?.Country) ? "" : $" страны «{_passport.Country}»";
    private static ClayFieldOptions Field(string label) => new() { Label = label, Placement = ClayLabelPlacement.Left };
    private static ClayTextOptions PassportOptions(string label) =>
        new() { Label = label, LabelPlacement = ClayLabelPlacement.Left, Disabled = true };
    private readonly int[] _revision = new int[3];
    private readonly List<(string Text, bool Warning)> _lines = [];
    private Employee? CurrentUser { get; set; }
    private EmployeeFields? _original, _edit;
    private EmployeePassport? _passport;
    private EmployeeAccount.Snapshot? _account;
    private bool _busy, _passportFailed, _disposed;
    private string? _message;
    private int _pending;
    private int? _focus;
    private bool _closeAfterRender;
    // Как в V4, права на конкретный набор изменений проверяются в EmployeeFields.ApplyAsync.
    private bool CanCommit => !_busy && !_disposed && _pending == 0 && _edit != null && CurrentUser != null;
    private bool Dirty => _edit != null && _original?.Changed(_edit) == true;
    private string? Report => Address("URI_report");
    [Inject] private NavigationManager Navigation { get; set; } = null!;
    private string Photos => Address("URI_user_photos") ?? Navigation.ToAbsoluteUri("photos.aspx").AbsoluteUri;
    private string? Address(string key) => Uri.TryCreate(Config[key], UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" && url.UserInfo.Length == 0 ? url.AbsoluteUri : null;

    private static ClayTextOptions TextOptions(string label, int limit) =>
        new() { Label = label, LabelPlacement = ClayLabelPlacement.Left, MaxLength = limit };

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            Circuit.Reconnected += ReconnectAsync;
            await RunAsync(LoadAsync);
        }
        if (_closeAfterRender && !_busy)
        {
            _closeAfterRender = false;
            if (!Dirty) await JS.InvokeVoidAsync("window.close");
        }
        if (_focus is int field && !_busy)
        {
            _focus = null;
            await JS.InvokeVoidAsync("clayUsersFields.focus", field);
        }
    }

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy || _disposed) return;
        _busy = true;
        _message = null;
        StateHasChanged();
        try { await work(); }
        catch (SqlException) { /* Контекст уже зарегистрирован DbManager. */ }
        catch (JSDisconnectedException) { }
        catch (InvalidOperationException ex) { _message = ex.Message; }
        finally
        {
            _initial = false;
            _busy = false;
            if (!_disposed) StateHasChanged();
        }
    }

    private async Task LoadAsync()
    {
        var user = (await Auth.GetAuthenticationStateAsync()).User;
        var actor = await Employee.GetCurrentWithRolesAsync(Db, user.Identity?.Name);
        var row = await EmployeeFields.ReadAsync(Db, EmployeeId);
        if (_disposed) return;
        CurrentUser = actor;
        _presence = row == null || actor == null ? null : new ClayPresenceTarget(
            ClayPresenceKey.Create("inventory", "employee", row.Id), async (principal, token) =>
            {
                using var independent = Db.CreateIndependent();
                var current = await Employee.GetCurrentWithRolesAsync(independent, principal.Identity?.Name, token);
                if (current?.Id != actor.Id || await EmployeeFields.ReadAsync(independent, row.Id) == null)
                    return null;
                var edit = EmployeeFields.Privileged(principal) || current.HasRole(Роли.Кадровик);
                return new ClayPresenceAccess(current.Id, current.Name,
                    edit ? ClayPresenceActivity.Editing : ClayPresenceActivity.Viewing);
            });
        _organization = row?.OrganizationId is int organizationId && !string.IsNullOrWhiteSpace(row.OrganizationName)
            ? new PersonLookup { Id = organizationId, Name = row.OrganizationName } : null;
        _original = row;
        _edit = row is null ? null : row with { };
        _passport = null;
        _passportFailed = false;
        _account = null;
        _lines.Clear();
        if (row is null)
        {
            _message = "Сотрудник с указанным идентификатором не найден.";
            return;
        }
        if (!row.IsGroup && row.PersonId is int person)
        {
            try { _passport = await EmployeePassport.ReadAsync(Db, Documents, person, actor?.Language); }
            catch (SqlException) { _passportFailed = true; }
        }
        await ReadStatusAsync(row);
    }

    private async Task ReadStatusAsync(EmployeeFields row)
    {
        _lines.Clear();
        _account = null;
        _account = await Accounts.ReadAsync(row, CurrentUser);
        var lines = await EmployeeNotifications.AccountAsync(row, _account.Status, Clock.GetUtcNow(),
            utc => JS.InvokeAsync<int>("clayGridTimeZone.getOffsetMinutes", utc.ToString("O")));
        _lines.AddRange(lines);
    }

    private Task UnlockAsync() => RunAsync(async () =>
    {
        if (_account?.CanUnlock != true || CurrentUser == null) return;
        var user = (await Auth.GetAuthenticationStateAsync()).User;
        var principal = user.Identity?.Name;
        try
        {
            if (!await Accounts.UnlockAsync(principal, CurrentUser.Id, EmployeeId))
                _message = "Разблокировка недоступна.";
        }
        finally
        {
            _account = null;
            _lines.Clear();
            CurrentUser = await Employee.GetCurrentWithRolesAsync(Db, principal);
            if (await EmployeeFields.ReadAsync(Db, EmployeeId) is { } row) await ReadStatusAsync(row);
        }
    });

    private async Task SaveAsync(bool close)
    {
        if (!CanCommit) return;
        if (!Dirty)
        {
            if (close) await JS.InvokeVoidAsync("window.close");
            return;
        }

        await RunAsync(async () =>
        {
            var snapshot = _edit! with { };
            var user = (await Auth.GetAuthenticationStateAsync()).User;
            _message = await _original!.ApplyAsync(Db, snapshot, user, CurrentUser!.Id);
            if (_message != null)
            {
                if (_message == EmployeeFields.MissingLastName) _focus = 0;
                else if (_message == EmployeeFields.MissingFirstName) _focus = 1;
                return;
            }

            _original = snapshot;
            if (_disposed || _edit != snapshot) return;
            if (close) _closeAfterRender = true;
            else await LoadAsync();
        });
    }

    private async Task RussianAsync(int index, string? value)
    {
        if (_edit is not { } row || _busy) return;
        if (index == 0) row.Surname = value;
        else if (index == 1) row.Given = value;
        else row.Patronymic = value;
        var revision = ++_revision[index];
        if (string.IsNullOrWhiteSpace(value)) return;
        _pending++;
        try
        {
            var translated = await EmployeeFields.TransliterateAsync(Db, value);
            if (!_disposed && ReferenceEquals(row, _edit) && revision == _revision[index])
                English(index, translated);
        }
        catch (SqlException) { }
        finally { _pending--; }
    }

    private void English(int index, string? value)
    {
        if (_edit == null || _busy) return;
        _revision[index]++;
        if (index == 0) _edit.LastName = value;
        else if (index == 1) _edit.FirstName = value;
        else _edit.MiddleName = value;
    }

    private static bool Mismatch(string? passport, string? actual) =>
        !string.Equals(passport ?? "", actual ?? "", StringComparison.OrdinalIgnoreCase);

    private RenderFragment DossierValue(string? value, string missing) => builder =>
    {
        if (!string.IsNullOrWhiteSpace(value)) { builder.AddContent(0, value); return; }
        if (Address("URI_person_form") is string url && _original?.PersonId is int person)
        {
            builder.OpenElement(1, "a");
            builder.AddAttribute(2, "href", QueryHelpers.AddQueryString(url, "id", person.ToString()));
            builder.AddAttribute(3, "target", "_blank");
            builder.AddAttribute(4, "rel", "noopener");
            builder.AddAttribute(5, "title", "Открыть досье физ.лица");
            builder.AddContent(6, missing);
            builder.CloseElement();
        }
        else builder.AddContent(7, missing);
    };

    private Task OpenPhotosAsync() => OpenWindowAsync(QueryHelpers.AddQueryString(Photos, "Id", EmployeeId.ToString()), $"photos-{EmployeeId}");

    private async Task OpenWindowAsync(string url, string key)
    {
        if (!await Windows.OpenAsync(url, key)) _message = "Браузер заблокировал открытие окна.";
    }
    private Task OpenReportAsync() => OpenWindowAsync(
        $"{Report}?/INVENTORY/Receipt&rc:parameters=false&rs:ClearSession=true&Id={EmployeeId}&DT={Clock.GetUtcNow():yyyyMMddHHmmss}",
        $"UserEquipment_{EmployeeId}");

    private Task ReconnectAsync() => InvokeAsync(() => RunAsync(async () =>
    {
        _account = null;
        _lines.Clear();
        var user = (await Auth.GetAuthenticationStateAsync()).User;
        CurrentUser = await Employee.GetCurrentWithRolesAsync(Db, user.Identity?.Name);
        if (await EmployeeFields.ReadAsync(Db, EmployeeId) is { } current)
            await ReadStatusAsync(current);
    }));

    private async Task<ClayEditorCancelChoice> ChooseAsync(bool allowReset)
    {
        var parameters = new DialogParameters { [nameof(ClayEditorCancelDialog.AllowReset)] = allowReset };
        var dialog = await Dialogs.ShowAsync<ClayEditorCancelDialog>("Отмена изменений", parameters);
        return await dialog.Result is { Canceled: false, Data: ClayEditorCancelChoice choice }
            ? choice : ClayEditorCancelChoice.Continue;
    }

    private async Task ResetAsync()
    {
        if (Dirty)
        {
            var parameters = new DialogParameters
            {
                [nameof(ClayEditorCancelDialog.AllowReset)] = false,
                [nameof(ClayEditorCancelDialog.CloseText)] = "Обновить без сохранения"
            };
            var dialog = await Dialogs.ShowAsync<ClayEditorCancelDialog>("Обновить данные?", parameters);
            if (await dialog.Result is not { Canceled: false, Data: ClayEditorCancelChoice.CloseWithoutSaving }) return;
        }
        await RunAsync(LoadAsync);
    }

    private async Task CancelAsync()
    {
        var choice = Dirty ? await ChooseAsync(true) : ClayEditorCancelChoice.CloseWithoutSaving;
        if (choice == ClayEditorCancelChoice.Continue) return;
        if (choice == ClayEditorCancelChoice.ResetAndStay)
        {
            await RunAsync(LoadAsync);
            return;
        }
        _edit = _original is null ? null : _original with { };
        _closeAfterRender = true;
    }

    private async Task ConfirmNavigationAsync(LocationChangingContext context)
    {
        if (_busy || Dirty && await ChooseAsync(false) != ClayEditorCancelChoice.CloseWithoutSaving)
            context.PreventNavigation();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        Circuit.Reconnected -= ReconnectAsync;
    }
}
