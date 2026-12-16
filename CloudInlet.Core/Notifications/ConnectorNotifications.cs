namespace CloudInlet.Core.Notifications;

public sealed record ConnectorNoticeState(string Id, string Name, string Installed, string? Available, bool Restart);

/// <summary>Only an actual version change can announce a completed update.</summary>
public sealed class ConnectorNotifications
{
    public const string Group = "connectors";
    private readonly Dictionary<string, string> _installed = new(StringComparer.Ordinal);
    private string? _last;
    private ConnectorNoticeState[] _activated = [];
    private bool _initial = true;

    public NotificationBatch Observe(ConnectorNoticeState[] items, NotificationPreferences preferences)
    {
        var changed = items.Where(i => _installed.TryGetValue(i.Id, out var old) &&
            Version.TryParse(old, out var previous) && Version.TryParse(i.Installed, out var current) && current > previous).ToArray();
        _installed.Clear();
        foreach (var item in items) _installed[item.Id] = item.Installed;
        var restart = items.Where(i => i.Restart).ToArray();
        var available = items.Where(i => i.Available is not null).ToArray();
        var enabled = preferences.Enabled && preferences.ConnectorUpdates;
        var list = !enabled ? [] : restart.Length > 0 ? restart : changed.Length > 0 ? changed : available;
        var action = new NotificationCommand(NotificationAction.ViewConnectors);
        var clear = _initial || _last is not null;
        _initial = false;
        if (list.Length == 0)
        {
            if (enabled && _activated.Length > 0 && _activated.All(i => _installed.GetValueOrDefault(i.Id) == i.Installed))
                return new([], []);
            _activated = [];
            _last = null;
            return new([], clear ? [Group] : []);
        }
        var needsRestart = restart.Length > 0;
        var updated = needsRestart || changed.Length > 0;
        var key = (needsRestart ? "restart|" : updated ? "installed|" : "available|") +
            string.Join("|", list.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => i.Id + "@" + (updated ? i.Installed : i.Available)));
        if (_last == key) return new([], []);
        _last = key;
        _activated = needsRestart ? [] : changed;
        var name = list.Length == 1 ? list[0].Name + " " + (updated ? list[0].Installed : list[0].Available) : $"{list.Length} connectors";
        var title = updated ? "Connector update installed" : "Connector update available";
        var message = needsRestart ? $"{name}. Restart CloudInlet to activate the changes." :
            updated ? $"{name}. The new version is ready to use." : $"{name}. Review the update in Cloud services.";
        NotificationButton manage = new("Manage", action);
        return new([new(Group, "status", title, message, action, needsRestart
            ? [new("Restart", new(NotificationAction.RestartConnectors)), manage] : [manage], CanDismiss: !needsRestart)], []);
    }
}
