namespace N64;

public sealed partial class Machine
{
    internal enum Event { Vi, Compare, PiDma, SiDma, SpTask, AiBuffer, Count }

    private readonly long[] _eventTime = new long[(int)Event.Count];

    /// <summary>Cycle time of the earliest pending event; the CPU loop runs until it reaches this.</summary>
    public long NextEventTime;

    private void InitScheduler()
    {
        Array.Fill(_eventTime, long.MaxValue);
        NextEventTime = long.MaxValue;
    }

    internal void Schedule(Event e, long time)
    {
        _eventTime[(int)e] = time;
        if (time < NextEventTime) NextEventTime = time;
    }

    internal void Cancel(Event e)
    {
        _eventTime[(int)e] = long.MaxValue;
        RecomputeNext();
    }

    private void RecomputeNext()
    {
        long next = long.MaxValue;
        foreach (long t in _eventTime) if (t < next) next = t;
        NextEventTime = next;
    }

    private void ServiceEvents()
    {
        while (true)
        {
            int due = -1;
            long best = long.MaxValue;
            for (int i = 0; i < _eventTime.Length; i++)
                if (_eventTime[i] <= Cycles && _eventTime[i] < best) { best = _eventTime[i]; due = i; }
            if (due < 0) break;
            _eventTime[due] = long.MaxValue;
            switch ((Event)due)
            {
                case Event.Vi: OnViEvent(); break;
                case Event.Compare: Cpu.OnCompareEvent(); break;
                case Event.PiDma: OnPiDmaDone(); break;
                case Event.SiDma: OnSiDmaDone(); break;
                case Event.SpTask: OnSpTaskDone(); break;
                case Event.AiBuffer: OnAiBufferEvent(); break;
            }
        }
        RecomputeNext();
    }
}
