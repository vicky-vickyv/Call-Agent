using IVRAgent.Application.Dashboard;

namespace IVRAgent.Api.Infrastructure;

public sealed class HostEnvironmentInfo : IHostEnvironmentInfo
{
    private readonly IWebHostEnvironment _env;
    public HostEnvironmentInfo(IWebHostEnvironment env) => _env = env;
    public string EnvironmentName => _env.EnvironmentName;
}
