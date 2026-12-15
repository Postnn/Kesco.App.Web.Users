using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Jfif;
using MetadataExtractor.Formats.Jpeg;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;
using SkiaSharp;

namespace Kesco.App.Web.Users.Services;

/// <summary>Проверки V4. Пустое значение означает, что соответствующая проверка пройдена.</summary>
public sealed record PhotoChecks(string? Date = null, string? PixelFormat = null, string? Size = null,
    string? Resolution = null, string? Format = null, string? AdditionalInfo = null)
{
    /// <summary>Разрешено передать файл на серверную проверку полномочий.</summary>
    [JsonIgnore]
    public bool Valid => this == new PhotoChecks();
}

/// <summary>Общая проверка и запись оригинала из Blazor и совместимого обработчика V4.</summary>
public static class PhotoUpload
{
    /// <summary>Предел чтения для проверки, включая заведомо слишком большой файл.</summary>
    public const int ReadLimit = 1024 * 1024;
    private static readonly JsonSerializerOptions LegacyJson = new() { PropertyNamingPolicy = null };

    /// <summary>Регистрирует загрузку только для авторизованных пользователей.</summary>
    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/PhotoUploader.ashx", HandleAsync).RequireAuthorization();

    /// <summary>Валидирует дату, геометрию, разрешение и фактически декодируемый файл.</summary>
    public static PhotoChecks Validate(byte[] bytes, DateTime? taken, DateTime today, bool check)
    {
        var result = new PhotoChecks(
            Date: taken == null ? check ? null : "Не указана дата фотографирования." :
                taken.Value.Date > today.Date ? taken.Value.ToString("dd.MM.yyyy") : null,
            Size: bytes.Length > 65536 ? $"{bytes.Length} Bytes" : null);
        if (bytes.Length == 0) return result with { AdditionalInfo = "Не выбрана фотография" };
        if (bytes.Length > ReadLimit) return result;
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(bytes));
            if (codec == null) return result with { AdditionalInfo = "Не удалось прочитать изображение" };
            if (codec.EncodedFormat != SKEncodedImageFormat.Jpeg)
                return result with { Format = "Формат не JPEG!" };
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (!EmployeePhotoEndpoint.Fits(width, height))
                return result with { AdditionalInfo = "Превышен допустимый размер изображения" };

            using var stream = new MemoryStream(bytes, writable: false);
            var tags = ImageMetadataReader.ReadMetadata(stream);
            var jpeg = tags.OfType<JpegDirectory>().FirstOrDefault();
            if (jpeg == null || jpeg.GetInt32(JpegDirectory.TagNumberOfComponents) != 3 ||
                jpeg.GetInt32(JpegDirectory.TagDataPrecision) != 8)
                result = result with { PixelFormat = "Требуется RGB, 24 бита" };

            var (x, y) = Resolution(tags);
            if (x != 300 || y != 300 || Math.Round((double)width / height, 2) != 0.75)
                result = result with { Resolution = $"{width}x{height}x{y}" };

            using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
                return result with { AdditionalInfo = "Фотография повреждена" };
            return result;
        }
        catch (Exception ex) when (ex is ImageProcessingException or MetadataException or IOException or ArgumentException or OverflowException)
        {
            return result with { AdditionalInfo = "Фотография повреждена" };
        }
    }

    private static (double X, double Y) Resolution(IReadOnlyList<MetadataExtractor.Directory> tags)
    {
        var exif = tags.OfType<ExifIfd0Directory>().FirstOrDefault();
        if (exif != null && exif.TryGetDouble(ExifDirectoryBase.TagXResolution, out var x) &&
            exif.TryGetDouble(ExifDirectoryBase.TagYResolution, out var y))
        {
            var scale = exif.TryGetInt32(ExifDirectoryBase.TagResolutionUnit, out var unit) && unit == 3 ? 2.54 : 1;
            return (x * scale, y * scale);
        }
        var jfif = tags.OfType<JfifDirectory>().FirstOrDefault();
        if (jfif == null || !jfif.TryGetInt32(JfifDirectory.TagUnits, out var units) || units is not (1 or 2))
            return (0, 0);
        var factor = units == 2 ? 2.54 : 1;
        return (jfif.GetInt32(JfifDirectory.TagResX) * factor, jfif.GetInt32(JfifDirectory.TagResY) * factor);
    }

    /// <summary>Повторная проверка перед единственным вызовом процедуры.</summary>
    public static async Task<PhotoChecks> CommitAsync(DbManager db, string? login, int id, byte[] bytes, DateTime? taken, TimeProvider clock)
    {
        var result = Validate(bytes, taken, clock.GetLocalNow().Date, false);
        if (result.Valid)
            await EmployeePhotoAlbum.AddAsync(db, login, id, taken!.Value, bytes);
        return result;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, DbManager db, TimeProvider clock, CancellationToken ct)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        IResult Error(string message, int status) =>
            Results.Json(new PhotoChecks(AdditionalInfo: message), LegacyJson, statusCode: status);
        if (!request.HasFormContentType || request.ContentLength > ReadLimit + 65536)
            return Error("Проверьте размер и формат запроса.", 400);
        if (request.Headers["Sec-Fetch-Site"] == "cross-site" ||
            request.Headers.Origin.Count > 0 && !string.Equals(request.Headers.Origin.ToString(),
                $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            return Error("Запрос с другого сайта отклонён.", 403);
        var query = request.Query;
        _ = query["idp"];
        var check = query["check"] == "1";
        if (!int.TryParse(query["uid"], out var id) || id <= 0)
            return Error("Не указан код сотрудника.", 400);
        DateTime? taken = null;
        if (!string.IsNullOrWhiteSpace(query["date"]))
        {
            if (!DateTime.TryParseExact(query["date"], ["dd.MM.yyyy", "yyyy-MM-dd", "yyyyMMdd", "yyyyMMddHHmmss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Error("Некорректная дата съёмки.", 400);
            taken = date;
        }
        try
        {
            if (check && (await Employee.GetCurrentAsync(db, context.User.Identity?.Name, ct) == null ||
                await EmployeePhotoAlbum.ReadAsync(db, id, ct) is not { IsGroup: false, CanAdd: true }))
                return Error("Нет прав на добавление фотографии.", 403);
            var form = await request.ReadFormAsync(new FormOptions
            {
                MultipartBodyLengthLimit = ReadLimit, ValueCountLimit = 16, ValueLengthLimit = 4096
            }, ct);
            if (form.Files.GetFiles("photo").Count != 1 || form.Files["photo"] is not { Length: > 0 } file)
                return Error("Не выбрана фотография.", 400);
            using var memory = new MemoryStream();
            await file.CopyToAsync(memory, ct);
            var bytes = memory.ToArray();
            var result = check ? Validate(bytes, taken, clock.GetLocalNow().Date, true)
                : await CommitAsync(db, context.User.Identity?.Name, id, bytes, taken, clock);
            return Results.Json(result, LegacyJson);
        }
        catch (InvalidDataException) { return Error("Не удалось прочитать файл.", 400); }
        catch (UnauthorizedAccessException) { return Error("Нет прав на добавление фотографии.", 403); }
        catch (SqlException) { return Error("Сервер отклонил загрузку фотографии.", 500); }
    }
}
