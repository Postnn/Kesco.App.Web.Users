using Clayzor.Lib.Entities.Inventory;

namespace Kesco.App.Web.Users.Components.Pages;

/// <summary>Строки RefreshUserStatus в порядке V4. Важность определяется до перевода времени в зону клиента.</summary>
public static class EmployeeNotifications
{
    /// <summary>Формирует свежий набор уведомлений о текущей учётной записи.</summary>
    public static async Task<IReadOnlyList<(string Text, bool Warning)>> AccountAsync(
        EmployeeFields employee, EmployeeAccountStatus? status, DateTimeOffset now,
        Func<DateTime, ValueTask<int>> offsetMinutes)
    {
        if (!employee.AccountDisabled.HasValue) return [];
        var lines = new List<(string, bool)>();
        if (status?.IsAccountLocked == 1) lines.Add(("учетная запись заблокирована", true));
        await AddDateAsync(employee.AccountExpires, "действует до", "действует до");
        await AddDateAsync(status?.PwdLastSet, "пароль был изменён", null);
        await AddDateAsync(status?.PwdExpires, "срок действия пароля истекает", "срок действия пароля истек");
        return lines;

        async Task AddDateAsync(DateTime? date, string caption, string? expired)
        {
            if (date is null) return;
            var utc = DateTime.SpecifyKind(date.Value, DateTimeKind.Utc);
            var warning = expired != null && utc <= now.UtcDateTime;
            var local = utc.AddMinutes(await offsetMinutes(utc));
            lines.Add(($"{(warning ? expired : caption)}: {local:dd.MM.yy HH:mm:ss}", warning));
        }
    }
}
