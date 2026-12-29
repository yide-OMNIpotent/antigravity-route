using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AntigravityRoute
{
    enum RouteMode { Ready, Running, Fluctuating, Paused, Recovering, Locked, Stopped }

    class RouteClock
    {
        internal static readonly RouteClock Live = new RouteClock();
        readonly Stopwatch timer = Stopwatch.StartNew();
        internal virtual long Now { get { return timer.ElapsedMilliseconds; } }
        internal virtual DateTime Utc { get { return DateTime.UtcNow; } }
    }

    sealed class RouteStatus
    {
        internal RouteMode Mode;
        internal DateTime Last, Since;
        internal long Age, Next, ProbeAge, SinceRecovery = -1, RecoveryDuration;
        internal int RecoveredDenials;
        internal int Streak, Denials, Source;
        internal string Incident, Cause, Detail, Escalation;
        internal ExitResult Result;
        internal bool Probing;
        internal RouteException Fault;
    }

    sealed class GateEvent
    {
        internal string Kind;
        internal RouteStatus Status;
        internal long Duration;
        internal DateTime Time;
    }

    sealed class ProbeRound
    {
        internal readonly long Generation, Id, Start;
        internal ProbeRound(long generation, long id, long start)
        { Generation = generation; Id = id; Start = start; }
    }

    sealed class ExitGate
    {
        internal const long Lifetime = 90000;
        readonly RouteClock clock;
        readonly object sync = new object();
        internal object Sync { get { return sync; } }
        internal event Action<bool> Revoked;
        readonly Queue<GateEvent> events = new Queue<GateEvent>();
        long lastTick, due, epoch, sequence, incidentStart, firstMatch, lastManual = -5000;
        DateTime last, since;
        long lastCheckpoint, recoveredAt = -1, recoveryDuration;
        int recoveredDenials;
        int recordedDenials;
        RouteMode mode = RouteMode.Ready;
        ProbeRound active;
        ExitResult result;
        int streak, failures, denied, source;
        string incident, cause, detail, escalation, recentFailure;
        RouteException fault;

        internal ExitGate(ExitResult accepted, RouteClock clock)
        { this.clock = clock; lastTick = accepted.Monotonic; last = accepted.Time; due = lastTick + 30000; result = accepted; }

        internal static bool Fresh(ExitResult accepted, RouteClock clock)
        { return accepted != null && accepted.State == ExitState.Match && !accepted.HardFailure && clock.Now - accepted.Monotonic < Lifetime; }

        bool InPause { get { return mode == RouteMode.Paused || mode == RouteMode.Recovering || mode == RouteMode.Locked; } }
        bool Open { get { return mode == RouteMode.Running || mode == RouteMode.Fluctuating; } }

        // A pause that later rounds can lift. A lock is not.
        internal bool Waiting
        { get { lock (sync) { Tick(); return mode == RouteMode.Paused || mode == RouteMode.Recovering; } } }

        internal void Start()
        {
            lock (sync)
            {
                Tick();
                if (mode != RouteMode.Ready) throw new RouteException(Fault.Stale, "launch");
                mode = RouteMode.Running;
                Emit("started");
            }
        }

        void Tick()
        {
            long now = clock.Now;
            if ((Open || mode == RouteMode.Ready) && now - lastTick >= Lifetime)
            {
                bool wasReady = mode == RouteMode.Ready;
                Begin("evidence_expired", recentFailure);
                if (wasReady) due = now;
            }
            if (InPause && denied != recordedDenials && now - lastCheckpoint >= 30000)
            {
                lastCheckpoint = now; recordedDenials = denied; Emit("checkpoint");
            }
            if (mode == RouteMode.Recovering && now - firstMatch >= Lifetime)
            { streak = 0; mode = RouteMode.Paused; due = now; Emit("recovery_expired"); }
        }

        void Begin(string reason, string extra)
        {
            mode = RouteMode.Paused;
            incident = Guid.NewGuid().ToString("N").Substring(0, 12);
            incidentStart = clock.Now;
            since = clock.Utc;
            cause = reason;
            detail = extra;
            escalation = null;
            denied = streak = recordedDenials = 0;
            lastCheckpoint = incidentStart;
            epoch++;
            Emit("paused");
        }

        internal RouteStatus Status()
        {
            lock (sync) { Tick(); return Read(); }
        }

        RouteStatus Read()
        {
            return new RouteStatus { Mode = mode, Last = last, Since = since, Age = Math.Max(0, clock.Now - lastTick),
                Next = Math.Max(0, due - clock.Now), Streak = streak, Denials = denied, Incident = incident,
                Cause = cause, Escalation = escalation, Detail = detail, Result = result, Fault = fault,
                Probing = active != null, ProbeAge = active == null ? 0 : clock.Now - active.Start, Source = source,
                SinceRecovery = recoveredAt < 0 ? -1 : clock.Now - recoveredAt, RecoveryDuration = recoveryDuration, RecoveredDenials = recoveredDenials };
        }

        void Emit(string kind)
        {
            events.Enqueue(new GateEvent { Kind = kind, Status = Read(), Time = clock.Utc,
                Duration = incident == null ? 0 : Math.Max(0, clock.Now - incidentStart) });
            if (Revoked != null && (kind == "paused" || kind == "power_resume" || kind == "locked" || kind == "stopped"))
                Revoked(kind == "locked" || kind == "stopped");
        }

        internal GateEvent[] Drain()
        {
            lock (sync) { var list = events.ToArray(); events.Clear(); return list; }
        }

        internal long Admit(long? prior)
        {
            lock (sync)
            {
                Tick();
                if (mode == RouteMode.Stopped) throw new OperationCanceledException();
                if (!Open)
                {
                    if (InPause) denied++;
                    throw new RouteException(Fault.Stale, "relay_gate");
                }
                if (prior.HasValue && prior.Value != epoch) throw new RouteException(Fault.Io, "relay_epoch");
                return epoch;
            }
        }

        internal bool MayContinue(long generation)
        { lock (sync) { Tick(); return Open && generation == epoch; } }

        internal void CountRevokedRequest()
        { lock (sync) if (InPause) denied++; }

        internal ProbeRound TryStart()
        {
            lock (sync)
            {
                Tick();
                if (active != null || mode == RouteMode.Ready || mode == RouteMode.Locked || mode == RouteMode.Stopped || clock.Now < due) return null;
                active = new ProbeRound(epoch, ++sequence, clock.Now);
                source = 0;
                return active;
            }
        }

        internal void ProbeSource(ProbeRound round, int index)
        { lock (sync) if (Object.ReferenceEquals(round, active)) source = index; }

        // The expected exit has just been seen. This counts at once while the other source is still being asked;
        // a pause is lifted by complete rounds only.
        internal void Confirm(ProbeRound round)
        {
            lock (sync)
            {
                Tick();
                if (!Open || !Object.ReferenceEquals(round, active) || round.Id <= invalidThrough) return;
                lastTick = clock.Now;
                last = clock.Utc;
            }
        }

        internal bool Trigger()
        {
            lock (sync)
            {
                Tick();
                if (mode == RouteMode.Ready || mode == RouteMode.Locked || mode == RouteMode.Stopped || active != null ||
                    clock.Now - lastManual < 5000) return false;
                lastManual = due = clock.Now;
                return true;
            }
        }

        internal void Resume()
        {
            lock (sync)
            {
                if (mode == RouteMode.Locked || mode == RouteMode.Stopped || mode == RouteMode.Ready) return;
                invalidThrough = sequence;
                if (!InPause) Begin("power_resume", null);
                else { epoch++; streak = 0; mode = RouteMode.Paused; Emit("power_resume"); }
                due = clock.Now;
                // Keep the single-flight slot occupied until the cancelled probe actually unwinds.
            }
        }

        internal bool Apply(ProbeRound round, ExitResult value)
        {
            lock (sync)
            {
                if (round == null || !Object.ReferenceEquals(active, round)) return false;
                active = null;
                Tick();
                // An expiry detected at the request gate may happen while a valid probe is still running.
                // Only power/stop/lock invalidates an active result, not ordinary expiration.
                if (round.Id <= invalidThrough ||
                    mode == RouteMode.Locked || mode == RouteMode.Stopped) return false;
                result = value;
                long now = clock.Now;
                if (value.HardFailure)
                {
                    var failure = value.State == ExitState.Mismatch ? new RouteException(Fault.Mismatch, "exit_compare") :
                        value.State == ExitState.Family ? new RouteException(Fault.Family, "exit_address") :
                        value.Failures.FirstOrDefault(e => e != null && (e.Fault == Fault.Authentication || e.Fault == Fault.Tls || e.Fault == Fault.FrontOwner));
                    Lock(failure ?? new RouteException(Fault.Io, "hard_probe"));
                    return true;
                }
                if (!value.Enough || now - value.Monotonic >= Lifetime || value.Monotonic < round.Start || value.Monotonic > now)
                {
                    failures++;
                    streak = 0;
                    recentFailure = String.Join("/", value.Failures.Select((e, i) => e == null ? "" :
                        (i == 0 ? "ipify_" : "aws_") + e.Fault + "_" + e.Stage).Where(s => s.Length > 0));
                    mode = InPause ? RouteMode.Paused : RouteMode.Fluctuating;
                    long retryAfter = value.Failures.Where(e => e != null).Select(e => (long)e.RetryAfterSeconds * 1000).DefaultIfEmpty(0).Min();
                    due = now + Math.Max(retryAfter, failures == 1 ? 5000 : 10000);
                    return true;
                }
                last = value.Time;
                lastTick = value.Monotonic;
                failures = 0;
                recentFailure = null;
                if (InPause && ++streak == 1)
                {
                    mode = RouteMode.Recovering;
                    firstMatch = lastTick;
                    due = now + 5000;
                    Emit("recovering");
                    return true;
                }
                bool recovered = InPause;
                mode = RouteMode.Running;
                due = Math.Max(now, round.Start + 30000);
                if (recovered)
                {
                    recoveredAt = now; recoveryDuration = now - incidentStart; recoveredDenials = denied;
                    Emit("recovered");
                    incident = cause = detail = escalation = null; streak = denied = 0;
                }
                return true;
            }
        }

        long invalidThrough;
        internal void Abandon(ProbeRound round)
        { lock (sync) if (Object.ReferenceEquals(active, round)) active = null; }

        internal bool Lock(RouteException error)
        {
            lock (sync)
            {
                if (mode == RouteMode.Locked || mode == RouteMode.Stopped) return false;
                if (!InPause) Begin(error.Stage, error.Evidence);
                else { escalation = error.Stage; if (error.Evidence != null) escalation += "/" + error.Evidence; }
                mode = RouteMode.Locked;
                fault = error;
                invalidThrough = sequence;
                epoch++;
                Emit("locked");
                return true;
            }
        }

        internal void Stop()
        {
            lock (sync)
            {
                if (mode == RouteMode.Stopped) return;
                mode = RouteMode.Stopped;
                invalidThrough = sequence;
                epoch++;
                Emit("stopped");
            }
        }
    }
}
