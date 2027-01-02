using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using AxmolHub.Agent;
using AxmolHub.Agent.Acp;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed partial class ChatExecutionCoordinator
{
    private sealed record AcpPendingPermission(
        AcpPermissionRequest Request,
        string ToolName,
        ToolRisk Risk,
        string? NormalizedCommandArgsJson,
        AcpDirectoryGrantCandidate? DirectoryGrant,
        TaskCompletionSource<AcpPermissionOutcome> Completion);

    private readonly AcpHostPool _acpHostPool = new();
    private readonly ConcurrentDictionary<(string ConversationId, string CallId), AcpPendingPermission> _acpPermissions = new();

    private bool TryGetAcpPendingRisk(string conversationId, string callId, out ToolRisk risk)
    {
        if (_acpPermissions.TryGetValue((conversationId, callId), out var pending))
        {
            risk = pending.Risk;
            return true;
        }
        risk = default;
        return false;
    }

    private bool TryGetAcpCommandVerbForGrant(string conversationId, string callId, out string? verbKey)
    {
        if (_acpPermissions.TryGetValue((conversationId, callId), out var pending))
        {
            verbKey = pending.NormalizedCommandArgsJson is not null
                ? ChatTools.TrustCandidateVerb(
                    ToolNames.RunCommand,
                    pending.NormalizedCommandArgsJson,
                    ScopeFor(conversationId).Workspace,
                    TrustedCommands)
                : null;
            return true;
        }
        verbKey = null;
        return false;
    }

    internal AcpDirectoryGrantCandidate? DirectoryGrantForApproval(string conversationId, string? callId)
        => callId is { Length: > 0 } && _acpPermissions.TryGetValue((conversationId, callId), out var pending)
            ? pending.DirectoryGrant
            : null;

    private void DisposeAcp()
    {
        foreach (var pair in _acpPermissions)
        {
            if (_acpPermissions.TryRemove(pair.Key, out var waiter))
                waiter.Completion.TrySetResult(AcpPermissionOutcome.Cancel());
        }
        _acpHostPool.Dispose();
    }

    internal Task EvictAcpProviderAsync(string providerId) => _acpHostPool.EvictProviderAsync(providerId);

    internal Task<ModelCapabilityBatch> ProbeAcpAsync(
        ModelProvider provider,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
        => _acpHostPool.ProbeAsync(provider, cancellationToken, forceRefresh);

    private void CancelAcpPermissionsFor(string conversationId)
    {
        foreach (var key in _acpPermissions.Keys.Where(k => k.ConversationId == conversationId).ToArray())
        {
            if (_acpPermissions.TryRemove(key, out var waiter))
                waiter.Completion.TrySetResult(AcpPermissionOutcome.Cancel());
        }
    }

    /// <summary>
    /// Resolves an in-flight ACP <c>session/request_permission</c> waiter directly from Hub's standard
    /// approval card without tearing down the live subprocess stream. Always replies <c>allow_once</c>
    /// to the subprocess so Hub remains the sole revocable authority for tool, verb, and directory grants.
    /// </summary>
    private bool TryResolveAcpApproval(
        string conversationId,
        string callId,
        bool approved,
        bool alwaysAllow,
        bool alwaysAllowVerb = false,
        bool allowDirectory = false)
    {
        if (!_acpPermissions.TryRemove((conversationId, callId), out var pending))
            return false;

        var toolName = pending.ToolName;
        var grantTool = approved && alwaysAllow && ToolApprovalPolicy.IsGrantable(pending.Risk);
        var workspace = ScopeFor(conversationId).Workspace;
        var verbKey = approved && alwaysAllowVerb && pending.NormalizedCommandArgsJson is not null
            ? ChatTools.TrustCandidateVerb(
                ToolNames.RunCommand,
                pending.NormalizedCommandArgsJson,
                workspace,
                TrustedCommands)
            : null;
        var grantedDir = approved && allowDirectory && pending.DirectoryGrant is not null
            ? AcpParsers.TryDirectoryGrantCandidate(pending.Request, workspace.Sandbox, workspace.Guards)
            : null;
        var directoryLanded = false;

        Sessions.Registry.TryUpdate(conversationId, opened =>
        {
            var at = opened.IndexOfToolCall(callId);
            if (at >= 0)
            {
                toolName = opened.Messages[at].ToolName ?? toolName;
                opened.Messages[at] = opened.Messages[at] with
                {
                    ApprovalState = approved ? ChatApprovalStates.Approved : ChatApprovalStates.Denied,
                };
            }
            opened.MarkEngaged();

            if (grantTool)
                ToolTrust.Add(opened.AutoApprovedTools, toolName);

            if (grantedDir is not null)
            {
                var guards = Guards;
                var readOnly = grantedDir.ReadOnly || WorkspacePaths.IsProtected(grantedDir.DirectoryPath, guards);
                var (write, read) = WorkspacePaths.SplitRoots(
                    readOnly ? opened.GrantedRoots : [.. opened.GrantedRoots, grantedDir.DirectoryPath],
                    readOnly ? [.. opened.ReadOnlyRoots, grantedDir.DirectoryPath] : opened.ReadOnlyRoots,
                    guards);
                opened.GrantedRoots = write;
                opened.ReadOnlyRoots = read;
                var key = WorkspacePaths.CanonicalRoot(grantedDir.DirectoryPath);
                directoryLanded = key is not null
                    && (readOnly ? read : write).Any(root =>
                        string.Equals(WorkspacePaths.CanonicalRoot(root), key, StringComparison.Ordinal));
            }
        });

        // Write app-wide trust grants outside the session registry lock.
        if (grantTool) TrustTool(toolName);
        if (verbKey is not null) TrustCommand(verbKey);

        if (!approved)
        {
            AuditApproval(conversationId, toolName, "refused (acp)");
        }
        else if (grantedDir is not null && directoryLanded)
        {
            Audit(conversationId,
                $"Granted directory (acp): {grantedDir.DirectoryPath}{(grantedDir.ReadOnly ? " (read-only)" : "")}");
            AuditApproval(conversationId, toolName, "approved (acp)");
        }
        else if (verbKey is not null)
        {
            AuditApproval(conversationId, verbKey, "always-allowed (acp)");
        }
        else if (grantTool)
        {
            AuditApproval(conversationId, toolName, "always-allowed (acp)");
        }
        else
        {
            AuditApproval(conversationId, toolName, "approved (acp)");
        }

        // Always send allow_once so revoking grants in Hub immediately takes effect on the pooled subprocess.
        var outcome = AcpParsers.SelectOption(pending.Request.Options, approved, alwaysAllow: false);
        pending.Completion.TrySetResult(outcome);
        Changed?.Invoke();
        return true;
    }

    private async IAsyncEnumerable<string> StreamAcpAsync(
        ChatRequest request,
        ConversationRun run,
        PoolSpeedProbe? speedProbe = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Token, cancellationToken);

        var (existingSessionId, groupDeltaPrompt, approvedTasks) = await ReadOnUiAsync(() =>
        {
            var conv = Sessions.Registry.Peek(run.ConversationId);
            if (conv is null) return ((string?)null, (string?)null, (IReadOnlyList<PlanTask>?)null);
            var tasks = ActiveApprovedPlan(conv)?.Tasks;
            if (run.MemberId is { Length: > 0 } memberId && conv.Members?.FirstOrDefault(m => m.Id == memberId) is { } member)
            {
                if (string.IsNullOrEmpty(member.AcpSessionId)
                    || !string.Equals(member.AcpProviderId ?? member.ProviderId, request.Provider.Id, StringComparison.Ordinal))
                    return ((string?)null, (string?)null, tasks);
                // Deliver incremental group messages added since this ACP member last ran.
                var start = Math.Clamp(member.AcpSyncedMessageCount, 0, conv.Messages.Count);
                var delta = new StringBuilder();
                var pending = conv.Messages.GetRange(start, conv.Messages.Count - start);
                foreach (var turn in ChatPipeline.ResolveReplies(pending, conv.Messages))
                {
                    if (turn.Role == ChatRoles.User && !string.IsNullOrWhiteSpace(turn.Text))
                    {
                        if (delta.Length > 0) delta.AppendLine().AppendLine();
                        if (!string.IsNullOrWhiteSpace(turn.AttachedContext))
                            delta.AppendLine(turn.AttachedContext).AppendLine();
                        delta.Append("User: ").Append(turn.Text);
                    }
                    else if (turn.Role == ChatRoles.Assistant
                             && !string.Equals(turn.SpeakerMemberId, member.Id, StringComparison.Ordinal)
                             && !string.IsNullOrWhiteSpace(turn.Text))
                    {
                        if (delta.Length > 0) delta.AppendLine().AppendLine();
                        var who = string.IsNullOrWhiteSpace(turn.SpeakerName) ? "Assistant" : turn.SpeakerName;
                        delta.Append('[').Append(who).Append("]: ").Append(turn.Text);
                    }
                }
                return (member.AcpSessionId, delta.Length > 0 ? delta.ToString() : null, tasks);
            }
            var sid = string.Equals(conv.AcpProviderId, request.Provider.Id, StringComparison.Ordinal)
                ? conv.AcpSessionId
                : null;
            return (sid, (string?)null, tasks);
        }).ConfigureAwait(false);

        var cwd = AcpProcessHost.ResolveWorkingDirectory(request.Scope.Workspace.WorkspaceRoot);

        var (promptText, promptImages, freshSessionHandoff) = BuildAcpPrompt(request);
        if (groupDeltaPrompt is { Length: > 0 }) promptText = groupDeltaPrompt;
        var runner = new AcpTurnRunner(_acpHostPool);
        var recordedCalls = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var completedCalls = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var recordedDiffKeys = new ConcurrentDictionary<(string ToolCallId, string PathKey), byte>();
        var fsWrittenKeys = new Dictionary<(string PathKey, string AfterHash), int>();

        var callbacks = new AcpTurnCallbacks
        {
            OnActivity = () => run.Touch(),
            OnReasoning = thought =>
            {
                speedProbe?.NoteToken(thought.Length);
                run.AppendReasoning(thought);
                SchedulePaint(run);
            },
            OnFinishReason = reason => run.NoteFinishReason(reason),
            OnDiagnostic = message => Audit(run.ConversationId, message),
            OnSessionBound = sid =>
            {
                RaiseOnUi(() =>
                {
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                    {
                        if (run.MemberId is { Length: > 0 } memberId
                            && opened.Members?.FirstOrDefault(m => m.Id == memberId) is { } member)
                        {
                            member.AcpSessionId = sid;
                            member.AcpProviderId = request.Provider.Id;
                        }
                        else
                        {
                            opened.AcpSessionId = sid;
                            opened.AcpProviderId = request.Provider.Id;
                        }
                    });
                });
            },
            OnToolStarted = async tc =>
            {
                speedProbe?.NoteToken();
                run.Touch();
                run.NoteToolCall();
                var toolName = AcpToolIdentity.Resolve(tc.Name, tc.Title, tc.Kind, tc.RawInputJson).ToolName;
                recordedCalls[tc.ToolCallId] = toolName;
                run.BeginTool(tc.ToolCallId, toolName);
                var said = run.LiveText;
                var thoughtFor = run.ReasoningElapsed;
                var argsJson = BuildAcpToolArgsJson(tc.Title, tc.RawInputJson);
                var callTurn = ChatTurn.FunctionCall(tc.ToolCallId, toolName, argsJson,
                    said.Length > 0 ? said : null, null, tc.ToolCallId, thoughtFor) with
                {
                    SpeakerMemberId = run.MemberId,
                    SpeakerName = run.MemberName,
                };
                await ApplyOnUiAsync(() =>
                {
                    run.BeginSegment();
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                        UpsertAcpToolCall(opened, tc.ToolCallId, toolName, argsJson, newTurn: callTurn));
                    ToolActivityChanged?.Invoke(run.ConversationId, toolName, false);
                    Changed?.Invoke();
                }).ConfigureAwait(false);
            },
            OnToolUpdated = async tc =>
            {
                var toolName = AcpToolIdentity.Resolve(tc.Name, tc.Title, tc.Kind, tc.RawInputJson).ToolName;
                recordedCalls[tc.ToolCallId] = toolName;
                var argsJson = BuildAcpToolArgsJson(tc.Title, tc.RawInputJson);
                var changed = false;
                await ApplyOnUiAsync(() =>
                {
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                        (_, changed) = UpsertAcpToolCall(opened, tc.ToolCallId, toolName, argsJson, appendIfMissing: false));
                    if (changed) Changed?.Invoke();
                }).ConfigureAwait(false);
            },
            OnToolCompleted = async tc =>
            {
                var failed = tc.Failed;
                // What the frame carried is the one thing a report of "the agent did not report output"
                // cannot answer on its own, so the ending is written down before it is interpreted.
                var identity = AcpToolIdentity.Resolve(tc.Name, tc.Title, tc.Kind, tc.RawInputJson);
                Audit(run.ConversationId,
                    $"ACP tool {identity.ToolName} · status={tc.Status ?? "none"} · kind={identity.Kind} · "
                    + $"title=\"{identity.Title}\" · fields={tc.WireFields ?? "-"}");
                var resultText = string.IsNullOrWhiteSpace(tc.OutputText)
                    ? tc.NoOutputText
                    : ToolResultCap.ApplyTokenBudget(tc.OutputText!, 12000);
                ChatChangeReference[] diffRefs = [];
                if (!failed && tc.Diffs is { Count: > 0 })
                {
                    var liveWorkspace = await ReadOnUiAsync(() => ScopeFor(run.ConversationId).Workspace)
                        .ConfigureAwait(false);
                    diffRefs = CaptureAcpToolDiffs(run.ConversationId, tc.ToolCallId, liveWorkspace, tc.Diffs,
                        recordedDiffKeys, fsWrittenKeys);
                }
                if (!completedCalls.TryAdd(tc.ToolCallId, 0))
                {
                    // ACP notifications can supply output or diff blocks after the terminal status. Update the
                    // existing result/revisions instead of recording another tool completion or replacing timing.
                    await ApplyOnUiAsync(() =>
                    {
                        Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                        {
                            var at = opened.Messages.FindLastIndex(t => t.Role == ChatRoles.Tool && t.ToolCallId == tc.ToolCallId);
                            if (at >= 0 && (opened.Messages[at].Text != resultText || opened.Messages[at].ToolFailed != failed))
                                opened.Messages[at] = opened.Messages[at] with { Text = resultText, ToolFailed = failed };
                            if (diffRefs.Length > 0)
                                AttachChangeRefs(opened, tc.ToolCallId, diffRefs);
                        });
                        Changed?.Invoke();
                    }).ConfigureAwait(false);
                    return;
                }
                var elapsed = run.EndTool(tc.ToolCallId);
                var toolName = recordedCalls.GetValueOrDefault(tc.ToolCallId) ?? identity.ToolName;
                var resultTurn = ChatTurn.FunctionResult(tc.ToolCallId, resultText, failed,
                    facts: elapsed is { } span ? new ToolRunFacts(null, span) : null) with
                {
                    SpeakerMemberId = run.MemberId,
                    SpeakerName = run.MemberName,
                };
                run.RecordToolCompletion();
                if (failed) run.NoteToolFailure();
                await ApplyOnUiAsync(() =>
                {
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                    {
                        var argsJson = BuildAcpToolArgsJson(tc.Title, tc.RawInputJson);
                        UpsertAcpToolCall(opened, tc.ToolCallId, toolName, argsJson,
                            newTurn: ChatTurn.FunctionCall(tc.ToolCallId, toolName, argsJson) with
                            {
                                SpeakerMemberId = run.MemberId,
                                SpeakerName = run.MemberName,
                            });
                        opened.AppendFunctionResult(resultTurn);
                        if (diffRefs.Length > 0)
                            AttachChangeRefs(opened, tc.ToolCallId, diffRefs);
                    });
                    ToolActivityChanged?.Invoke(run.ConversationId, toolName, true);
                    Changed?.Invoke();
                }).ConfigureAwait(false);
            },
            OnFileWritten = obs =>
            {
                // Record fs/write_text_file writes as standard fs_write turns so Changes / Diff / Undo
                // reflect external ACP edits identically to native Hub file writes.
                if (!obs.Failed && ChatChangeStore.IdFromResult(obs.Result) is not null
                    && obs.FullPath is { Length: > 0 } fullPath && obs.ContentLf is not null)
                {
                    var key = (NormalizePathKey(fullPath), HashAcpText(obs.ContentLf));
                    lock (fsWrittenKeys)
                        fsWrittenKeys[key] = fsWrittenKeys.GetValueOrDefault(key) + 1;
                }
                var syntheticId = "acp-write-" + Guid.NewGuid().ToString("N")[..12];
                var argsJson = JsonSerializer.Serialize(new { path = obs.Path });
                var callTurn = ChatTurn.FunctionCall(syntheticId, ToolNames.FsWrite, argsJson) with
                {
                    SpeakerMemberId = run.MemberId,
                    SpeakerName = run.MemberName,
                };
                var resultTurn = ChatTurn.FunctionResult(syntheticId, obs.Result, obs.Failed) with
                {
                    SpeakerMemberId = run.MemberId,
                    SpeakerName = run.MemberName,
                };
                RaiseOnUi(() =>
                {
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                    {
                        opened.Append(callTurn);
                        opened.AppendFunctionResult(resultTurn);
                        if (!obs.Failed)
                            RecordWriteFacts(opened, syntheticId, ToolNames.FsWrite, obs.Result, obs.Lines);
                    });
                    ToolActivityChanged?.Invoke(run.ConversationId, ToolNames.FsWrite, true);
                    Changed?.Invoke();
                });
            },
            OnPermissionRequested = async (permReq, ct) =>
            {
                var identity = AcpToolIdentity.Resolve(permReq.ToolCall.Name, permReq.ToolCall.Title,
                    permReq.ToolCall.Kind, permReq.ToolCall.RawInputJson);
                var toolName = identity.ToolName;
                var normalizedCommandArgs = identity.HubTool == AcpHubTool.None
                    && string.Equals(permReq.ToolCall.Kind, "execute", StringComparison.OrdinalIgnoreCase)
                    ? AcpParsers.ExtractCommandInput(permReq.ToolCall).NormalizedArgsJson
                    : null;
                var (mode, sessionGrant, liveWorkspace) = await ReadOnUiAsync(() =>
                {
                    var conv = Sessions.Registry.Peek(run.ConversationId);
                    var grantedInSession = conv is not null && ToolTrust.Contains(conv.AutoApprovedTools, toolName);
                    return (ApprovalModeFor(run.ConversationId), grantedInSession, ScopeFor(run.ConversationId).Workspace);
                }).ConfigureAwait(false);

                // A Hub tool's tier is the one native grading uses, so a memory note and a browser tab cost what
                // they cost there; anything else is read from the CLI's own kind, and an unknown name still asks.
                var risk = identity.HubTool == AcpHubTool.None
                    ? AcpParsers.ClassifyPermissionRisk(permReq, liveWorkspace.Sandbox, liveWorkspace.Guards,
                        TrustedCommands,
                        liveWorkspace.RequireNetworkApproval?.Invoke() == true,
                        liveWorkspace.WebAllowedDomains?.Invoke())
                    : ChatTools.RiskOf(identity.ToolName, AcpToolIdentity.UnwrapHubArguments(permReq.ToolCall.RawInputJson), liveWorkspace);
                var verbGrant = normalizedCommandArgs is not null
                    && risk is not (ToolRisk.CacheBreak or ToolRisk.SystemCommand)
                    && ChatTools.GrantedCommandVerb(ToolNames.RunCommand, normalizedCommandArgs, TrustedCommands);
                var granted = verbGrant || (ToolApprovalPolicy.IsGrantable(risk)
                              && (sessionGrant || ToolTrust.Contains(TrustedTools, toolName)));
                if (granted || !ToolApprovalPolicy.RequiresApproval(mode, risk))
                {
                    Audit(run.ConversationId,
                        $"Tool gate: {(granted ? "allowed-by-grant" : "allowed-by-mode")} (acp) "
                        + $"{permReq.ToolCall.Title} · {mode} · {risk}");
                    return AcpParsers.SelectOption(permReq.Options, approved: true, alwaysAllow: false);
                }

                var callId = permReq.ToolCall.ToolCallId;
                var preview = FormatAcpPermissionPreview(permReq);
                var argsJson = BuildAcpToolArgsJson(permReq.ToolCall.Title, permReq.ToolCall.RawInputJson);
                var directoryGrant = risk == ToolRisk.SystemCommand
                    ? AcpParsers.TryDirectoryGrantCandidate(permReq, liveWorkspace.Sandbox, liveWorkspace.Guards)
                    : null;

                var tcs = new TaskCompletionSource<AcpPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                _acpPermissions[(run.ConversationId, callId)] = new AcpPendingPermission(
                    permReq, toolName, risk, normalizedCommandArgs, directoryGrant, tcs);

                // Hold a tool bracket while waiting on the user so the inactivity deadline does not fire.
                run.BeginTool("acp-perm-" + callId, toolName);
                try
                {
                    await ApplyOnUiAsync(() =>
                    {
                        var seen = run.ConversationId == Sessions.Active?.Id;
                        Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                        {
                            var (idx, _) = UpsertAcpToolCall(opened, callId, toolName, argsJson,
                                newTurn: ChatTurn.FunctionCall(callId, toolName, argsJson, batchId: callId) with
                                {
                                    SpeakerMemberId = run.MemberId,
                                    SpeakerName = run.MemberName,
                                });
                            if (idx >= 0)
                            {
                                opened.Messages[idx] = opened.Messages[idx] with
                                {
                                    ApprovalState = ChatApprovalStates.Pending,
                                    ApprovalPreview = preview,
                                    ApprovalSeen = seen,
                                    ApprovalBatchId = callId,
                                };
                            }
                            opened.MarkEngaged();
                        });
                        Changed?.Invoke();
                        AttentionRequired?.Invoke(run.ConversationId, ChatAttentionKind.ToolApproval);
                    }).ConfigureAwait(false);

                    return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _acpPermissions.TryRemove((run.ConversationId, callId), out _);
                    RaiseOnUi(() =>
                    {
                        Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                        {
                            var idx = opened.IndexOfToolCall(callId);
                            if (idx >= 0 && opened.Messages[idx].ApprovalState == ChatApprovalStates.Pending)
                                opened.Messages[idx] = opened.Messages[idx] with { ApprovalState = ChatApprovalStates.Denied };
                        });
                        Changed?.Invoke();
                    });
                    return AcpPermissionOutcome.Cancel();
                }
                finally
                {
                    run.EndTool("acp-perm-" + callId);
                }
            },
            OnPermissionRefused = async (refused, identity, mode) =>
            {
                // Hub's own mode decided, not the person. The card says so, because the CLI's report of this
                // decision is "user denied permission" — a sentence about someone who never saw it.
                var callId = refused.ToolCall.ToolCallId;
                var preview = string.Format(HubStrings.Get("AcpRefusedByMode"), mode, identity.Kind) + "\n"
                              + FormatAcpPermissionPreview(refused);
                Audit(run.ConversationId, $"Refused by Hub {mode} mode (acp) {identity.ToolName} · kind={identity.Kind}");
                await ApplyOnUiAsync(() =>
                {
                    Sessions.Registry.TryUpdate(run.ConversationId, opened =>
                    {
                        var argsJson = BuildAcpToolArgsJson(refused.ToolCall.Title, refused.ToolCall.RawInputJson);
                        var (idx, _) = UpsertAcpToolCall(opened, callId, identity.ToolName, argsJson,
                            newTurn: ChatTurn.FunctionCall(callId, identity.ToolName, argsJson) with
                            {
                                SpeakerMemberId = run.MemberId,
                                SpeakerName = run.MemberName,
                            });
                        if (idx < 0) return;
                        opened.Messages[idx] = opened.Messages[idx] with
                        {
                            ApprovalState = ChatApprovalStates.Denied,
                            ApprovalPreview = preview,
                        };
                        opened.MarkEngaged();
                    });
                    Changed?.Invoke();
                }).ConfigureAwait(false);
            },
        };

        WorkspaceToolScope LiveWorkspace()
            => Dispatcher.UIThread.CheckAccess()
                ? ScopeFor(run.ConversationId).Workspace
                : Dispatcher.UIThread.InvokeAsync(() => ScopeFor(run.ConversationId).Workspace).GetAwaiter().GetResult();

        var hadPromptAuthFailure = request.Provider.AcpPromptAuthFailed;
        await foreach (var chunk in runner.RunPooledTurnAsync(
                           request.Provider,
                           cwd,
                           existingSessionId,
                           request.ModelName,
                           promptText,
                           promptImages,
                           request.Scope.Workspace,
                           callbacks,
                           turnMode: request.AcpMode,
                           requestedEffort: request.Reasoning,
                           workspaceProvider: LiveWorkspace,
                           cancellationToken: linked.Token,
                           mcpLaunch: AcpWorkspaceMcpLaunch(),
                           freshSessionHandoff: freshSessionHandoff,
                           contextText: request.AcpContext,
                           planTasks: approvedTasks,
                           turnGuidance: request.AcpTurnGuidance).ConfigureAwait(false))
        {
            yield return chunk;
        }
        if (hadPromptAuthFailure && !request.Provider.AcpPromptAuthFailed)
            await ApplyOnUiAsync(() => Providers.SaveProviders()).ConfigureAwait(false);
        if (run.MemberId is { Length: > 0 } syncedMemberId)
        {
            await ApplyOnUiAsync(() => Sessions.Registry.TryUpdate(run.ConversationId, opened =>
            {
                if (opened.Members?.FirstOrDefault(m => m.Id == syncedMemberId) is { } member)
                    member.AcpSyncedMessageCount = opened.Messages.Count;
            })).ConfigureAwait(false);
        }
    }

    private static AcpMcpLaunch? AcpWorkspaceMcpLaunch()
    {
        if (Environment.ProcessPath is not { Length: > 0 } command) return null;
        // In a framework-dependent development launch, dotnet needs the entry assembly before relay args.
        return new AcpMcpLaunch(command,
            string.Equals(Path.GetFileNameWithoutExtension(command), "dotnet", StringComparison.OrdinalIgnoreCase)
                ? [typeof(ChatExecutionCoordinator).Assembly.Location]
                : []);
    }

    private static (string Text, IReadOnlyList<(byte[] Bytes, string MediaType)> Images, string Handoff) BuildAcpPrompt(
        ChatRequest request)
    {
        var lastTurn = request.History.LastOrDefault();
        var endsWithUser = lastTurn?.Role == ChatRoles.User;
        var lastUser = endsWithUser ? lastTurn : null;
        var sb = new StringBuilder();

        // When binding a fresh external ACP session onto an existing Hub transcript, pass a compact handoff.
        if (request.History.Count > 1 || (!endsWithUser && request.History.Count > 0))
        {
            var prior = request.History
                .Where(t => (lastUser is null || !ReferenceEquals(t, lastUser))
                            && t.Role is ChatRoles.User or ChatRoles.Assistant
                            && !string.IsNullOrWhiteSpace(t.Text))
                .TakeLast(6)
                .ToList();
            if (prior.Count > 0)
            {
                sb.AppendLine("[Prior conversation context from Axmol Hub]");
                foreach (var turn in prior)
                {
                    var snippet = turn.Text.Length > 1200 ? turn.Text[..1200] + "…" : turn.Text;
                    sb.Append(turn.Role == ChatRoles.User ? "User: " : "Assistant: ");
                    sb.AppendLine(snippet);
                }
                sb.AppendLine("[Current user message]");
            }
        }

        var handoff = sb.ToString();
        sb.Clear();
        if (lastUser is not null)
        {
            if (!string.IsNullOrWhiteSpace(lastUser.AttachedContext))
            {
                sb.AppendLine(lastUser.AttachedContext);
                sb.AppendLine();
            }
            sb.Append(lastUser.Text);
        }
        else
        {
            sb.Append(request.AcpGoalActive
                ? "Continue working on the active goal from your previous step. Do not repeat already completed work; verify remaining steps and include [GOAL_COMPLETE] or [GOAL_BLOCKED] as the final standalone line when appropriate."
                : "Continue from the latest context above and complete the pending request.");
        }

        var images = new List<(byte[] Bytes, string MediaType)>();
        if (lastUser is not null && request.Images is not null)
        {
            foreach (var img in lastUser.Images)
            {
                if (request.Images(img) is { } data)
                    images.Add((data.ToArray(), img.MediaType));
            }
        }

        return (sb.ToString(), images, handoff);
    }

    private static (int Index, bool Changed) UpsertAcpToolCall(
        Conversation opened,
        string callId,
        string toolName,
        string argsJson,
        ChatTurn? newTurn = null,
        bool appendIfMissing = true)
    {
        var at = opened.IndexOfToolCall(callId);
        if (at < 0)
        {
            if (!appendIfMissing) return (-1, false);
            opened.Append(newTurn ?? ChatTurn.FunctionCall(callId, toolName, argsJson));
            return (opened.IndexOfToolCall(callId), true);
        }
        var existing = opened.Messages[at];
        if (existing.ToolName == toolName && existing.ToolArguments == argsJson)
            return (at, false);
        opened.Messages[at] = existing with { ToolName = toolName, ToolArguments = argsJson };
        return (at, true);
    }

    private static string BuildAcpToolArgsJson(string? title, string? rawInputJson)
    {
        if (!string.IsNullOrWhiteSpace(rawInputJson)) return rawInputJson;
        return JsonSerializer.Serialize(new { title = title ?? "Agent action" });
    }

    private static string FormatAcpPermissionPreview(AcpPermissionRequest req)
    {
        if (string.Equals(req.ToolCall.Kind, "execute", StringComparison.OrdinalIgnoreCase))
        {
            var (_, commandText, summary, bypassSandbox) = AcpParsers.ExtractCommandInput(req.ToolCall);
            var cmd = commandText.Length > 600 ? commandText[..600] + "…" : commandText;
            var header = bypassSandbox
                ? (string.IsNullOrWhiteSpace(summary) ? "[BypassSandbox]" : $"{summary} [BypassSandbox]")
                : summary;
            return string.IsNullOrWhiteSpace(header) ? cmd : $"{header}\n{cmd}";
        }

        var sb = new StringBuilder();
        sb.Append(req.ToolCall.Title);
        if (req.ToolCall.Locations.Count > 0)
        {
            sb.Append('\n');
            sb.Append(string.Join("\n", req.ToolCall.Locations));
        }
        if (!string.IsNullOrWhiteSpace(req.ToolCall.RawInputJson))
        {
            sb.Append('\n');
            var raw = req.ToolCall.RawInputJson!;
            sb.Append(raw.Length > 600 ? raw[..600] + "…" : raw);
        }
        return sb.ToString();
    }

    private ChatChangeReference[] CaptureAcpToolDiffs(
        string conversationId,
        string toolCallId,
        WorkspaceToolScope workspace,
        IReadOnlyList<AcpToolDiff> diffs,
        ConcurrentDictionary<(string ToolCallId, string PathKey), byte> recordedDiffKeys,
        Dictionary<(string PathKey, string AfterHash), int> fsWrittenKeys)
    {
        if (string.IsNullOrWhiteSpace(_dataRoot) || string.IsNullOrWhiteSpace(workspace.WorkspaceRoot) || diffs.Count == 0)
            return [];

        // Collapse sequential diffs for the same file within one tool call (A->B then B->C becomes A->C)
        // before checking against disk so multi-hunk calls keep the true pre-image and net line counts.
        var grouped = new Dictionary<string, (WorkspacePath Resolved, List<(string? OldLf, string NewLf)> Steps)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var diff in diffs)
        {
            if (string.IsNullOrWhiteSpace(diff.Path)) continue;
            var resolved = WorkspacePaths.ResolveWrite(workspace.Sandbox, diff.Path, workspace.Guards);
            if (!resolved.IsAllowed)
            {
                Audit(conversationId, $"ACP diff refused ({resolved.Verdict}): {resolved.Display}.");
                continue;
            }
            var pathKey = NormalizePathKey(resolved.Full);
            if (!grouped.TryGetValue(pathKey, out var entry))
            {
                entry = (resolved, []);
                grouped[pathKey] = entry;
                order.Add(pathKey);
            }
            entry.Steps.Add((diff.OldText is null ? null : TextEol.ToLf(diff.OldText), TextEol.ToLf(diff.NewText)));
        }

        var refs = new List<ChatChangeReference>(order.Count);
        foreach (var pathKey in order)
        {
            var (resolved, steps) = grouped[pathKey];
            if (recordedDiffKeys.ContainsKey((toolCallId, pathKey))) continue;

            var oldLf = steps[0].OldLf;
            var newLf = steps[0].NewLf;
            var chained = true;
            for (var i = 1; i < steps.Count; i++)
            {
                if (!string.Equals(steps[i].OldLf, newLf, StringComparison.Ordinal))
                {
                    chained = false;
                    break;
                }
                newLf = steps[i].NewLf;
            }
            if (!chained)
            {
                Audit(conversationId, $"ACP diff skipped for {resolved.Display} (non-contiguous multi-diff sequence).");
                continue;
            }
            if (string.Equals(oldLf, newLf, StringComparison.Ordinal)) continue;

            var newHash = HashAcpText(newLf);
            if (TryConsumeFsWritten(fsWrittenKeys, pathKey, newHash)) continue;

            // Guard against partial-snippet diffs corrupting Undo: only record a full-file revision when the
            // reported newText matches the file currently on disk.
            var snapshot = TextFile.Read(resolved.Full, TextFile.MaxWriteBytes);
            if (snapshot.State != TextFileState.Text
                || !string.Equals(TextEol.ToLf(snapshot.Text), newLf, StringComparison.Ordinal))
            {
                Audit(conversationId,
                    $"ACP diff skipped for {resolved.Display} (disk content does not match reported newText).");
                continue;
            }

            try
            {
                var revision = ChatChangeStore.Prepare(_dataRoot, conversationId, resolved.Full,
                    workspace.WorkspaceRoot, oldLf, newLf, out var lease);
                using (lease)
                    ChatChangeStore.CompleteRevision(_dataRoot, revision);
                recordedDiffKeys.TryAdd((toolCallId, pathKey), 0);
                refs.Add(new ChatChangeReference(
                    ChatChangeStore.RelativeToRoot(revision.Path, revision.Root), revision.Id, revision.Lines));
            }
            catch (IOException ex)
            {
                Audit(conversationId, $"ACP diff snapshot failed for {resolved.Display}: {ex.Message}");
            }
        }
        return refs.ToArray();
    }

    private static bool TryConsumeFsWritten(
        Dictionary<(string PathKey, string AfterHash), int> fsWrittenKeys,
        string pathKey,
        string afterHash)
    {
        var key = (pathKey, afterHash);
        lock (fsWrittenKeys)
        {
            if (!fsWrittenKeys.TryGetValue(key, out var count) || count <= 0) return false;
            if (count == 1) fsWrittenKeys.Remove(key);
            else fsWrittenKeys[key] = count - 1;
            return true;
        }
    }

    private static string NormalizePathKey(string fullPath)
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? fullPath.ToUpperInvariant() : fullPath;

    private static string HashAcpText(string lfText)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lfText)));
}
