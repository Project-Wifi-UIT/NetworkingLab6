using Clinic;

public enum QueueLane { Appointment = 0, WalkIn = 1, Return = 2 }

public sealed record QueueEntry(long TicketNumber, QueueLane Lane, long EnqueueSequence);
public sealed record QueueSelection(QueueEntry Entry, QueueLane NextLane);
public sealed record QueuePosition(long TicketNumber, int Position);

// Pure scheduling operations. The caller owns persistence and concurrency.
// A nonempty lane gets at least one turn every three calls, even with continuous
// arrivals in other lanes. With k predecessors in its own lane, a visit is served
// within 3*(k+1) calls. At the demo cadence of 10 seconds per call, two new walk-ins
// in an empty walk-in lane have a 60-second bound. Real elapsed time depends on service.
public static class Schedule
{
    public static QueueSelection? Next(IEnumerable<QueueEntry> waiting, QueueLane cursor)
    {
        if (!Enum.IsDefined(cursor)) throw new ArgumentOutOfRangeException(nameof(cursor));

        var entries = waiting.ToArray();
        for (int offset = 0; offset < 3; offset++)
        {
            var lane = (QueueLane)(((int)cursor + offset) % 3);
            var entry = entries.Where(e => e.Lane == lane)
                .OrderBy(e => e.EnqueueSequence).ThenBy(e => e.TicketNumber).FirstOrDefault();
            if (entry is not null)
                return new QueueSelection(entry, (QueueLane)(((int)lane + 1) % 3));
        }
        return null;
    }

    public static QueuePosition[] ProjectPositions(IEnumerable<QueueEntry> waiting, QueueLane cursor)
    {
        var copy = waiting.ToList();
        var result = new List<QueuePosition>(copy.Count);
        while (Next(copy, cursor) is { } selection)
        {
            result.Add(new QueuePosition(selection.Entry.TicketNumber, result.Count + 1));
            copy.Remove(selection.Entry);
            cursor = selection.NextLane;
        }
        return result.ToArray();
    }

    public static QueuePosition[] ProjectFifo(IEnumerable<QueueEntry> waiting) => waiting
        .OrderBy(e => e.EnqueueSequence).ThenBy(e => e.TicketNumber)
        .Select((entry, index) => new QueuePosition(entry.TicketNumber, index + 1)).ToArray();

    // Compatibility with the starter Store, which only registers tickets and has no cursor.
    // F3 should use QueueService.GetPositions with the persisted cursor once integrated.
    public static Ticket[] Order(IEnumerable<Ticket> tickets)
    {
        var all = tickets.ToArray();
        var waiting = all.Where(t => t.State == "Waiting1").ToArray();
        var positions = ProjectPositions(waiting.Select(t => new QueueEntry(t.Number,
            t.Appointment ? QueueLane.Appointment : QueueLane.WalkIn, t.Number)), QueueLane.Appointment);
        var byNumber = waiting.ToDictionary(t => t.Number);
        return positions.Select(p => byNumber[p.TicketNumber])
            .Concat(all.Where(t => t.State != "Waiting1")).ToArray();
    }
}
