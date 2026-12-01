namespace AxmolHub.Core;

/// <summary>
/// The keys the conversation list sorts sessions into. A key is still a reading of a path rather than an identity
/// somebody invented — <see cref="Workspace"/> derives it from the session's directory
/// (<see cref="Conversation.WorkspaceRoot"/>) — so moving a directory and re-pointing the sessions that used it
/// moves the group with them. What is stored now is the other half of the question: <i>which</i> directories are
/// workspaces at all lives in <see cref="WorkspaceStore"/>, because a workspace whose last session was deleted or
/// put away is still the place somebody named, and a group that vanished with its sessions took its ＋ and its
/// 编辑路径 entry point along with them.
///
/// <para>Some of the keys name a bucket rather than a place: sessions with no workspace at all and the heading
/// the workspace groups hang under. Those are real states of the list, not paths, so they get a constant instead
/// of a spelling.</para>
///
/// <para>A key doubles as the identity of a group in the saved collapse state, which is why <see cref="Workspace"/>
/// canonicalizes rather than passing the path through: the same directory under two spellings must be one group
/// that folds and unfolds as one.</para>
/// </summary>
public static class SessionGroupKey
{
    /// <summary>
    /// Sessions that were never pointed at a directory — plain chats, which the list labels "Chats". The key
    /// says <c>recent</c> and the label does not, and that is deliberate: this string is also the identity a saved
    /// collapse preference is filed under, so renaming it would orphan what the user already chose.
    /// </summary>
    public const string Recent = "recent";

    /// <summary>
    /// The node every <see cref="Workspace"/> group hangs under. It is a heading rather than a bucket: it holds no
    /// sessions of its own, and it exists because "which of these rows are about a project" is a question the list
    /// should answer before a person reads a single folder name.
    /// </summary>
    public const string Workspaces = "workspaces";

    /// <summary>The group one workspace directory owns, or <c>null</c> when the session has no workspace and
    /// belongs to <see cref="Recent"/>.</summary>
    public static string? Workspace(string? root)
    {
        var canonical = WorkspacePaths.CanonicalRoot(root);
        return canonical is null ? null : "ws:" + canonical;
    }

    /// <summary>What the group is called on screen: the folder, not the whole path — a sidebar two hundred
    /// pixels wide cannot show a path, and the tooltip already gives it in full. A drive root has no folder name
    /// to take, so it is named by the root itself.</summary>
    public static string LabelFor(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return "";
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed + Path.DirectorySeparatorChar;
    }
}
