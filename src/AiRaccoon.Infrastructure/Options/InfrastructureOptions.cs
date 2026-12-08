using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Options;

/// <summary>
///     Where the installation lives: a user-scope bank is shared by all projects, a project-scope bank belongs to one
///     project (see docs/work/records/wip/features-agent-memory/spec-issue-1.md, FR-MEM-1.3).
/// </summary>
public enum InstallScope
{
    User,
    Project
}

/// <summary>Library options; the caller builds these from IConfiguration or environment variables.</summary>
public sealed record InfrastructureOptions
{
    public required string DataRoot { get; init; }

    public string Rid { get; init; } = RuntimeInformation.RuntimeIdentifier;

    public required InstallScope Scope { get; init; }

    /// <summary>
    ///     When true, Warning and above are written to a file beside the bank instead of the
    ///     console — nothing reaches stdout/stderr (owner ruling 2026-08-09, amended by ADR-0156 on
    ///     2026-12-05).
    /// </summary>
    public bool Quiet { get; init; }

    /// <summary>
    ///     The level <c>--log-level</c> or <c>AIRACCOON_LOG_LEVEL</c> named, or null when neither did.
    ///     Null leaves the quiet file on its Warning floor and a non-quiet run on the host's console
    ///     default. Resolved once at the CLI boundary by <c>LogLevelSetting.Resolve</c>.
    /// </summary>
    public LogLevel? LogLevel { get; init; }
}
