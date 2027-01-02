using System;

namespace GitOrbita.Repository.Session;

// D37 direct browse header.
//
// CommitStore's hot columns need only a small subset of a commit object:
//
//   ContentAddress Sha
//   ContentAddress[] Parents
//   author name/email, author timestamp
//   committer timestamp
//   normalized subject
//
// The regular CommitRecord cannot be used as the source for this path because
// it retains full message text, the tree root, committer identity, and string
// forms of every object id. Those fields are needed by detail/checkup/star
// consumers, not by the flow/track browse columns. Reading them for every row
// was one of the remaining costs after D36 removed the repeated directory work.
//
// CommitHeader is intentionally a value type with plain fields. The loader
// appends the bytes/strings into its own temporary columns and releases the
// header immediately, so the browse path never retains one object per commit.
// The parent array is owned by the repository for the duration of the current
// enumeration step. Callers must consume it before requesting the next header
// and must not mutate it; the direct loader copies parent ids into its own CSR
// columns and never stores this array.
//
// The type stays in Session (the public repository boundary) rather than in
// Internal because IRepositorySession exposes the streaming method. It is a
// projection of the existing D3/D4 contract, not a second object model: object
// ids are still full 20-byte ContentAddress values (R-1), and a missing parent
// is still represented by the absence of a header row that later becomes an
// explicit Boundary/Missing edge in CommitStore (R-17). No new hashing scheme,
// object type, or cache format is introduced here.

/// <summary>
/// Lean commit fields consumed by the direct browse loader.
/// </summary>
/// <remarks>
/// The header is a streaming projection: it is valid for the current step of
/// <see cref="IRepositorySession.ReadCommitHeadersAsync"/> and does not retain
/// full message text, tree root, committer identity, or display strings for
/// object ids. The direct loader copies the fields into CommitStore columns.
/// </remarks>
public readonly struct CommitHeader
{
    // The 20-byte commit address. This is the same ContentAddress used by the
    // existing session API; the browse loader never converts it to a 40-char
    // display string (R-1, R-24 for the fixed-width storage).
    public readonly ContentAddress Sha;

    // Parent addresses in original commit-object order. Empty means root. A
    // parent in this array is not necessarily inside the current browse window;
    // CommitStoreLoader decides Boundary versus Missing after topological order
    // and window truncation, so the header must not pre-decide that state
    // (R-17).
    public readonly ContentAddress[] Parents;

    // Author identity. The array/string is the exact UTF-8 value decoded by the
    // repository; AuthorEmail is null when the signature did not contain an
    // angle-bracketed mail token, matching Signature.MailAddress. The loader
    // maps null to an empty arena string as before.
    public readonly string AuthorName;
    public readonly string? AuthorEmail;

    // Raw author timestamp: Unix seconds plus the original offset in minutes.
    // Keeping the raw pair avoids losing the author's local timezone and avoids
    // constructing DateTimeOffset on the hot browse path (D9). The offset is
    // computed by the same legacy signature parser rule as ReadCommitAsync, so
    // both paths expose identical column values.
    public readonly long AuthorSeconds;
    public readonly short AuthorOffsetMinutes;

    // Raw committer timestamp. CommitStore needs it for track/star ordering and
    // for the GraphRow committer-time field; committer name/email and message
    // body are deliberately not part of this header. Detail reads use the full
    // Commit path lazily.
    public readonly long CommitterSeconds;
    public readonly short CommitterOffsetMinutes;

    // Normalized subject (same CrackGitMessage rule as Commit.Subject). The
    // full message string is never allocated by the header parser, so a commit
    // with a large body does not make the browse window retain that body.
    public readonly string Subject;

    /// <summary>
    /// Creates a header from already-parsed commit fields.
    /// </summary>
    public CommitHeader(
        ContentAddress sha,
        ContentAddress[] parents,
        string authorName,
        string? authorEmail,
        long authorSeconds,
        short authorOffsetMinutes,
        long committerSeconds,
        short committerOffsetMinutes,
        string subject)
    {
        this.Sha = sha;
        this.Parents = parents;
        this.AuthorName = authorName;
        this.AuthorEmail = authorEmail;
        this.AuthorSeconds = authorSeconds;
        this.AuthorOffsetMinutes = authorOffsetMinutes;
        this.CommitterSeconds = committerSeconds;
        this.CommitterOffsetMinutes = committerOffsetMinutes;
        this.Subject = subject;
    }
}
