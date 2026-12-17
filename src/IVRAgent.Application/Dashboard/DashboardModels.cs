namespace IVRAgent.Application.Dashboard;

public sealed class DashboardCallRowDto
{
    public string? callSid { get; set; }
    public string? caller { get; set; }
    public string? direction { get; set; }
    public string? flow { get; set; }
    public string? persona { get; set; }
    public string? startedAt { get; set; }
    public string? endedAt { get; set; }
    public double? durationSeconds { get; set; }
    public string? status { get; set; }
    public string? outcome { get; set; }
    public bool recording { get; set; }
    public int turns { get; set; }
    public bool aiHandled { get; set; }
    public bool? known { get; set; }
    public bool? verified { get; set; }
    public bool active { get; set; }
    public string? endFlow { get; set; }
    public string? menuChoice { get; set; }
    public bool requestSaved { get; set; }
    public string? requestId { get; set; }
}

public sealed class DashboardDataResult
{
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public object? Payload { get; set; }

    public static DashboardDataResult BadRequest(string error) => new() { Ok = false, Error = error };
}

public sealed class DashboardCallDetailResult
{
    public bool Found { get; set; }
    public object? Payload { get; set; }
}
