using System.ComponentModel.DataAnnotations;

namespace Aurex.SyncAgent.Configuration;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    [Required]
    public string AgentId { get; init; } = Environment.MachineName;

    [Range(5, 3600)]
    public int SyncIntervalSeconds { get; init; } = 30;

    [Range(1, 300)]
    public int ControllerPollSeconds { get; init; } = 2;

    [Range(1, 300)]
    public int RemoteCommandPollSeconds { get; init; } = 2;

    [Required]
    public string DatabasePath { get; init; } = @"C:\ProgramData\Aurex\agent.db";

    public bool OpenDashboardOnStart { get; init; } = true;

    [Required]
    public CloudOptions Cloud { get; init; } = new();

    [Required]
    public ControllerOptions Controller { get; init; } = new();
}

public sealed class CloudOptions
{
    public bool Enabled { get; init; }

    [Required, Url]
    public string BaseUrl { get; init; } = "https://example.com/api/";

    public string Token { get; init; } = "";
}

public sealed class ControllerOptions
{
    public bool Enabled { get; init; }

    [Url]
    public string BaseUrl { get; init; } = "http://192.168.3.254/";

    public string ApiPath { get; init; } = "HttpApi";
    public string ApiKey { get; init; } = "";
    public string BasicUsername { get; init; } = "";
    public string BasicPassword { get; init; } = "";

    [Range(0, 3)]
    public int Door { get; init; }

    // Set only after the installer verifies the distinct exit relay/channel.
    [Range(0, 3)]
    public int? ExitDoor { get; init; }

    public string Serial { get; init; } = "";

    public bool ManageCards { get; init; } = true;
}
