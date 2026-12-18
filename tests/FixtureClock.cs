using System;

namespace AntigravityRoute
{
    sealed class FixtureClock : RouteClock
    {
        internal long Millis;
        internal DateTime Wall = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
        internal override long Now { get { return Millis; } }
        internal override DateTime Utc { get { return Wall.AddMilliseconds(Millis); } }
    }

}
