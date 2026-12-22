using Clinic;

static class Schedule
{
    // F2: replace registration order with the persisted rotating queue.
    public static Ticket[] Order(IEnumerable<Ticket> tickets) => tickets.ToArray();
}
