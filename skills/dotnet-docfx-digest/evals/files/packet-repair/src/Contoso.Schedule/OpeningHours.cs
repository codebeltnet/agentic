using System;

namespace Contoso.Schedule;

/// <summary>Describes a working day. The closing time itself counts as closed.</summary>
public sealed class OpeningHours
{
    private readonly TimeOnly _open;
    private readonly TimeOnly _close;

    /// <summary>Creates opening hours from the opening and closing time.</summary>
    public OpeningHours(TimeOnly open, TimeOnly close) => (_open, _close) = (open, close);

    /// <summary>Returns whether the given time falls within the opening hours.</summary>
    public bool IsOpen(TimeOnly time) => time >= _open && time < _close;
}
