namespace AxmolHub.Core;

/// <summary>
/// The read-only Hub state a request's tools are answered from, captured on the UI thread when the request is
/// built. Assembled rather than read on demand because a tool call can be answered long after the request that
/// offered it — after a window closed, even — and the answer has to describe the Hub the person approved it in.
///
/// <para>It lives here rather than in the app because both tool surfaces read it: the native pipeline's
/// <c>project_list</c>/<c>engine_list</c>/<c>toolchain_status</c> and the ACP workspace MCP server, which serves the
/// same declarations to an external CLI. A second snapshot type would be a second place for the two to disagree.</para>
/// </summary>
public sealed record HubReadOnlySnapshot(
    IReadOnlyList<HubProjectSummary> Projects,
    IReadOnlyList<HubEngineSummary> Engines,
    IReadOnlyList<HubToolchainSummary> Toolchains);

/// <summary>One registered Axmol project, as Hub's project list shows it.</summary>
public sealed record HubProjectSummary(
    string Name,
    string Path,
    string EngineVersion,
    string Platform,
    string Configuration,
    string BuildStatus);

/// <summary>One installed engine version and the channel it came from.</summary>
public sealed record HubEngineSummary(string Version, string Channel);

/// <summary>One toolchain row and what detection last said about it.</summary>
public sealed record HubToolchainSummary(string Name, string Status, bool Detected);
