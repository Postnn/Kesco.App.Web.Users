using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Kesco.App.Web.Users.Services;

/// <summary>Уведомляет редактор текущего окна о восстановлении соединения.</summary>
public sealed class UsersCircuit : CircuitHandler
{
    internal event Func<Task>? Reconnected;
    private bool _connectedOnce;

    /// <inheritdoc />
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (_connectedOnce) return Reconnected?.Invoke() ?? Task.CompletedTask;
        _connectedOnce = true;
        return Task.CompletedTask;
    }
}
