namespace SerenaPool;

internal sealed record DashboardRequest(DashboardOperation Operation, long Number = 0, Guid? ResponseId = null);
