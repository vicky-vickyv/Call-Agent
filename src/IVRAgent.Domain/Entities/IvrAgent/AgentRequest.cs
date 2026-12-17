using System;
using System.Collections.Generic;

namespace IVRAgent.Domain.Entities.IvrAgent;

public partial class AgentRequest
{
    public int RequestId { get; set; }

    public string? CompanyId { get; set; }

    public string Flow { get; set; } = null!;

    public string Kind { get; set; } = null!;

    public string? SubmissionId { get; set; }

    public string? CallSid { get; set; }

    public string? CallerNumber { get; set; }

    public string? CustomerName { get; set; }

    public string? Phone { get; set; }

    public string? Reason { get; set; }

    public string? PreferredTime { get; set; }

    public string Status { get; set; } = null!;

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; }
}
