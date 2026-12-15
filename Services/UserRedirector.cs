using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Kesco.App.Web.Users.Services;

/// <summary>Два независимых контракта ссылок на досье сотрудника V4.</summary>
public static class UserRedirector
{
    /// <summary>Подключает адреса V4 без изменения маршрута карточки /user.</summary>
    public static void Map(WebApplication app)
    {
        app.MapGet("/user.aspx", (HttpContext context, IConfiguration config) =>
            Page(context.Request, config)).RequireAuthorization();
        app.MapGet("/user.ashx", HandlerAsync).RequireAuthorization();
    }

    private static string? Address(HttpRequest request, string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        if (address.StartsWith("~/", StringComparison.Ordinal)) address = request.PathBase + address[1..];
        if (address.StartsWith('/') && !address.StartsWith("//") && !address.Contains('\\')) return address;
        return Uri.TryCreate(address, UriKind.Absolute, out var u) &&
            u.Scheme is "http" or "https" && u.UserInfo.Length == 0 ? u.AbsoluteUri : null;
    }

    /// <summary>Страница принимает только исходный код сотрудника.</summary>
    public static IResult Page(HttpRequest request, IConfiguration config)
    {
        var id = request.Query["id"].ToString();
        if (id.Length == 0)
        {
            var search = Address(request, config["URI_user_search"]);
            if (search == null || new Uri(new Uri("http://localhost"), search).AbsolutePath.EndsWith("/user.aspx", StringComparison.OrdinalIgnoreCase))
                search = request.PathBase + "/search";
            return Results.Redirect(search);
        }
        var target = Address(request, config["URI_person_form"]);
        return target == null ? MissingTarget() : Results.Redirect(QueryHelpers.AddQueryString(target, "employeeid", id));
    }

    private static IResult MissingTarget() =>
        Results.Text("Не задан адрес досье лица (URI_person_form).", statusCode: 503);

    private static async Task<IResult> HandlerAsync(HttpContext context, IConfiguration config,
        [FromKeyedServices("DS_person")] DbManager db, CancellationToken ct)
    {
        var request = context.Request;
        var id = request.Query["id"].ToString();
        if (id.Length == 0) return Results.Empty;
        if (!int.TryParse(id, out var employee)) return Results.BadRequest();
        var target = Address(request, config["URI_person_form"]);
        if (target == null) return MissingTarget();
        try
        {
            var person = (await db.QueryRequiredAsync<int?>(SQLQueries.SELECT_КодЛицаПоКодуСотрудника,
                new { EmployeeId = employee }, ct)).SingleOrDefault();
            return Results.Redirect(PersonUrl(target, request.Query, person));
        }
        catch (SqlException)
        {
            // Отказ в чтении не является подтверждением отсутствия лица.
            return new Microsoft.AspNetCore.Http.HttpResults.RazorComponentResult<Clayzor.Lib.Web.Controls.Components.ClayErrorBar>
            { StatusCode = StatusCodes.Status500InternalServerError };
        }
    }

    /// <summary>Переносит именованные параметры с нормализацией ключей и кодированием значений.</summary>
    public static string PersonUrl(string target, IQueryCollection query, int? person)
    {
        var values = query.Where(p => p.Key.Length != 0).ToDictionary(p => p.Key.ToLowerInvariant(), p => (string?)p.Value.ToString());
        if (person.HasValue)
        {
            values["id"] = person.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values.TryAdd("hideoldver", "false");
        }
        else
        {
            values.Remove("id");
            values.TryAdd("employeeid", query["id"].ToString());
        }
        return QueryHelpers.AddQueryString(target, values);
    }
}
