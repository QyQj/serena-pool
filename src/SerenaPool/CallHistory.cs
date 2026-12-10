namespace SerenaPool;

internal sealed record CallHistory(int Capacity, CallLog[] Calls)
{
    public int ReplCalls => Calls.Sum(call => call.ReplCalls);
}
