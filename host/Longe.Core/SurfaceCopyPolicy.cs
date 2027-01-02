namespace Longe.Core;

// D-137 / R-104. Formal.SurfaceCopy. Actual identity, values and board revision are checked by the caller.
public static class SurfaceCopyPolicy
{
    public static bool Allowed(bool valid, bool confirmed, bool writable, bool toBoard, bool selected) =>
        valid && confirmed && writable && (!toBoard || selected);
}
