using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Microsoft.Data.SqlClient;

namespace Kesco.App.Web.Users.Services;

/// <summary>Печать пропуска через совместимый ReportExecution2005.</summary>
public sealed class EmployeeBadgeReport(HttpClient client, IConfiguration config)
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Rs = "http://schemas.microsoft.com/sqlserver/2005/06/30/reporting/reportingservices";

    /// <summary>Регистрация адаптера и защищённого обработчика пропусков.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddHttpClient<EmployeeBadgeReport>(http =>
        {
            http.Timeout = TimeSpan.FromSeconds(60);
            http.MaxResponseContentBufferSize = 24 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            UseDefaultCredentials = true,
            UseCookies = false,
            AllowAutoRedirect = false
        });
    }

    /// <summary>Отдаёт PDF только после проверки оператора и сотрудника.</summary>
    public static async Task<IResult> HandleAsync(HttpContext context, DbManager db, EmployeeBadgeReport report, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (!int.TryParse(context.Request.Query["uId"], out var id) || id <= 0)
            return Results.BadRequest("Не указан код сотрудника.");
        try
        {
            if (await Employee.GetCurrentAsync(db, context.User.Identity?.Name, ct) == null)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (await EmployeePhotoAlbum.ReadAsync(db, id, ct) == null) return Results.NotFound();
            var pdf = await report.RenderAsync(id, ct);
            context.Response.Headers.ContentDisposition = $"inline; filename=Report_{id}.pdf";
            return Results.Bytes(pdf, "application/octet-stream");
        }
        catch (SqlException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or FormatException or InvalidDataException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Text("Не удалось получить пропуск с сервера отчётов.", statusCode: 502);
        }
    }

    /// <summary>Открывает отдельный сеанс отчёта, задаёт код сотрудника и возвращает PDF.</summary>
    public async Task<byte[]> RenderAsync(int id, CancellationToken ct)
    {
        if (id <= 0 || !Uri.TryCreate(config["URI_report_srv"], UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new InvalidDataException("Проверьте URI_report_srv.");
        var loaded = await CallAsync(url, null, new XElement(Rs + "LoadReport",
            new XElement(Rs + "Report", "/INVENTORY/карточка")), ct);
        var execution = loaded.Element(Soap + "Header")?.Element(Rs + "ExecutionHeader")?.Element(Rs + "ExecutionID")?.Value;
        if (string.IsNullOrWhiteSpace(execution)) throw new InvalidDataException("Не получен идентификатор отчёта.");
        await CallAsync(url, execution, new XElement(Rs + "SetExecutionParameters",
            new XElement(Rs + "Parameters", new XElement(Rs + "ParameterValue",
                new XElement(Rs + "Name", "КодСотрудника"),
                new XElement(Rs + "Value", id.ToString(CultureInfo.InvariantCulture)))),
            new XElement(Rs + "ParameterLanguage", "en-us")), ct);
        var device = new XElement("DeviceInfo", new XElement("DpiX", 300), new XElement("DpiY", 300),
            new XElement("ColorDepth", 32), new XElement("OutputFormat", "PDF"),
            new XElement("StreamRoot", config["URI_styles"]));
        var rendered = await CallAsync(url, execution, new XElement(Rs + "Render",
            new XElement(Rs + "Format", "PDF"), new XElement(Rs + "DeviceInfo", device.ToString(SaveOptions.DisableFormatting))), ct);
        var result = rendered.Element(Soap + "Body")?.Element(Rs + "RenderResponse")?.Element(Rs + "Result")?.Value;
        var bytes = Convert.FromBase64String(result ?? "");
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) throw new InvalidDataException("Некорректный результат печати.");
        return bytes;
    }

    private async Task<XElement> CallAsync(Uri url, string? execution, XElement operation, CancellationToken ct)
    {
        var request = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap),
            execution == null ? null : new XElement(Soap + "Header", new XElement(Rs + "ExecutionHeader",
                new XElement(Rs + "ExecutionID", execution))), new XElement(Soap + "Body", operation));
        using var message = new HttpRequestMessage(HttpMethod.Post, url);
        message.Headers.Add("SOAPAction", $"\"{Rs}/{operation.Name.LocalName}\"");
        message.Content = new StringContent(request.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
        using var response = await client.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
        var xml = XElement.Parse(await response.Content.ReadAsStringAsync(ct));
        if (xml.Element(Soap + "Body")?.Element(Rs + (operation.Name.LocalName + "Response")) == null)
            throw new InvalidDataException("Неожиданный ответ сервера отчётов.");
        return xml;
    }
}
