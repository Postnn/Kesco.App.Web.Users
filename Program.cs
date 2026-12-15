using Clayzor.Lib.Web.Controls.Components.Presence;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.MedicalTests;
using Clayzor.Lib.Web.Controls;
using Clayzor.Lib.Web.Controls.Services;
using Clayzor.Lib.Web.Controls.Themes;
using Clayzor.Lib.Web.Settings;
using Kesco.App.Web.Users.Components;
using Kesco.App.Web.Users.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Components.Authorization;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;
using MudBlazor.Services;

var configDirectory = Environment.GetEnvironmentVariable("CLAYZOR_CONFIG");
ClayCorporateCulture.Apply(configDirectory);

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddClayDeployment(builder.Environment.ContentRootPath, configDirectory)
    .AddEnvironmentVariables();
builder.Configuration.RequireConnection(builder.Configuration["ClayGrid:Dynamic:ConnectionStringName"] ?? "DS_user");
var claySettings = builder.Configuration.BindClaySettings();
builder.Services.AddSingleton(claySettings);
DapperColumnMapper.Initialize();

builder.Services.AddScoped<ClayErrorService>();
builder.Services.AddScoped<ISqlErrorHandler>(sp => sp.GetRequiredService<ClayErrorService>());
builder.Services.AddScoped<DbManager>(sp => new DbManager(claySettings.ConnectionString,
    sp.GetRequiredService<ISqlErrorHandler>(), impersonationIdentityResolver: () => ClaySqlWindowsIdentity.ResolveAsync(sp)));
DbManager NamedDatabase(IServiceProvider services, string name) =>
    new(builder.Configuration.RequireConnection(name), services.GetRequiredService<ISqlErrorHandler>(),
        impersonationIdentityResolver: () => ClaySqlWindowsIdentity.ResolveAsync(services));

builder.Services.AddKeyedScoped<DbManager>("DS_person", (sp, _) => NamedDatabase(sp, "DS_person"));
builder.Services.AddKeyedScoped<DbManager>("DS_doc", (sp, _) => NamedDatabase(sp, "DS_doc"));
builder.Services.AddScoped(sp => new Clayzor.Lib.Web.DBSelect.Persons.PersonSelectDataSource(NamedDatabase(sp, "DS_person")));
builder.Services.AddScoped<Clayzor.Lib.Entities.Inventory.EmployeeAccount>();
builder.Services.AddClayEntityPresence();
builder.Services.AddScoped<UsersCircuit>();
builder.Services.AddScoped<CircuitHandler>(sp => sp.GetRequiredService<UsersCircuit>());
builder.Services.AddScoped<ClayDbReconnectService>();
builder.Services.AddScoped<ClayFormWindowService>();
builder.Services.AddSingleton<ClayDialogRegistry>();
builder.Services.AddTransient(sp => new Clayzor.Lib.Web.DBSelect.Locations.LocationSelectDataSource(
    sp.GetRequiredService<Clayzor.Lib.DALC.DbManager>()) { AllOpen = true });
builder.Services.AddScoped<Clayzor.Lib.Web.DBSelect.Employees.EmployeeSelectDataSource>(sp =>
    new(sp.GetRequiredService<DbManager>()) { ActiveOnly = true });
builder.Services.AddTransient(sp => new Clayzor.Lib.Web.DBSelect.Documents.DocumentSelectDataSource(
    NamedDatabase(sp, "DS_doc")));
builder.Services.AddClayTree(builder.Configuration);
var draftSettings = builder.Configuration.BindClayDraftSettings();
builder.Services.AddSingleton(draftSettings);
builder.Services.AddScoped<ClayDraftService>();

builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddInventoryThemePreferences(async sp =>
    (await sp.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync()).User);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddMudExtensions(cfg => cfg.WithDefaultDialogOptions(d =>
{
    d.DragMode = MudDialogDragMode.Simple;
    d.Animations = [];
    d.AnimateClose = false;
}));
builder.Services.AddHttpContextAccessor();
EmployeeBadgeReport.Register(builder.Services);

if (builder.Configuration["ClayKeys:Directory"] is { Length: > 0 } keys)
{
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keys))
        .SetApplicationName("Kesco.App.Web.Users");
}

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseClayStaticFiles();
app.UseAntiforgery();
app.UseAuthentication();
app.UseAuthorization();
if (draftSettings.Enabled)
    DraftKeyEndpoint.Map(app);
app.MapClayDialogResult();
UserRedirector.Map(app);
UserDataEndpoint.Map(app);
EmployeePhotoEndpoint.Map(app);
PhotoUpload.Map(app);
app.MapGet("/usercard.ashx", EmployeeBadgeReport.HandleAsync).RequireAuthorization();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
