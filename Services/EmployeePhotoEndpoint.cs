using System.Globalization;
using System.Security.Cryptography;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Microsoft.Data.SqlClient;
using SkiaSharp;

namespace Kesco.App.Web.Users.Services;

/// <summary>Совместимая выдача фотографий сотрудников для V4 и Clayzor.</summary>
public static class EmployeePhotoEndpoint
{
    private const int MaxPixels = 16_000_000;

    /// <summary>Регистрирует защищённую точку выдачи JPEG.</summary>
    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/photo.ashx", HandleAsync).RequireAuthorization();

    /// <summary>Проверяет действующего оператора перед чтением и условным ответом.</summary>
    public static async Task<IResult> HandleAsync(HttpContext context, DbManager db, IConfiguration config, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        if (context.User.Identity is not { IsAuthenticated: true, Name: { Length: > 0 } login })
            return Results.Unauthorized();

        IResult Placeholder(string name = "AlfNoPhoto.jpg")
        {
            var root = config["URI_styles"]?.TrimEnd('/');
            return string.IsNullOrEmpty(root) ? Results.NotFound() : Results.Redirect($"{root}/{name}");
        }

        var byEmployee = request.Query.ContainsKey("id");
        var key = request.Query[byEmployee ? "id" : "phId"].ToString();
        if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return Placeholder();
        var mini = request.Query["mini"] == "1";
        int width = 0;
        if (request.Query.TryGetValue("w", out var w) &&
            (!int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out width) || width is < 1 or > 4096))
            return Placeholder();

        EmployeePhoto? photo;
        Employee? actor;
        try
        {
            actor = await Employee.GetCurrentAsync(db, login, ct);
            if (actor == null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            photo = await EmployeePhoto.ReadAsync(db, byEmployee ? id : null, byEmployee ? null : id, mini, ct);
        }
        catch (SqlException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (photo?.Bytes is null)
            return Placeholder(mini ? "Empty.gif" : photo?.IsGroup == true ? "CommonEmployeeNoPhoto.jpg" : "AlfNoPhoto.jpg");
        if (photo.Bytes.Length is 0 or > 8_388_608 || photo.Modified is null)
            return Placeholder();

        var modified = DateTime.SpecifyKind(photo.Modified.Value, DateTimeKind.Utc);
        var digest = Convert.ToHexString(SHA256.HashData(photo.Bytes));
        var tag = $"\"{(mini ? "mini" : "normal")}-{(byEmployee ? "u" : "ph")}{id}-t{modified.Ticks}-w{width}-{actor.Id}-{digest}\"";
        using var codec = SKCodec.Create(new SKMemoryStream(photo.Bytes));
        if (codec == null || !Fits(codec.Info.Width, codec.Info.Height))
            return Placeholder();
        var targetWidth = width == 0 ? codec.Info.Width : width;
        var targetHeight = (long)targetWidth * codec.Info.Height / codec.Info.Width;
        if (targetHeight < 1 || targetHeight * targetWidth > MaxPixels)
            return Placeholder();

        using var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            return Placeholder();

        response.Headers.CacheControl = "private, no-cache";
        response.Headers.ETag = tag;
        response.Headers.LastModified = modified.ToString("R", CultureInfo.InvariantCulture);
        if (request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Tag == tag || t.Tag == "*") == true)
            return Results.StatusCode(StatusCodes.Status304NotModified);
        using var resized = targetWidth == bitmap.Width ? null : bitmap.Resize(
            new SKImageInfo(targetWidth, (int)targetHeight), new SKSamplingOptions(SKFilterMode.Linear));
        using var encoded = (resized ?? bitmap).Encode(SKEncodedImageFormat.Jpeg, 90);
        return Results.Bytes(encoded.ToArray(), "image/jpeg");
    }

    internal static bool Fits(int width, int height) =>
        width > 0 && height > 0 && (long)width * height <= MaxPixels;
}
