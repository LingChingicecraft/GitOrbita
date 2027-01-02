using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using GitOrbita.Repository.Session;

namespace GitOrbita.Repository.Internal;

// D37 direct commit-header parser.
//
// The regular commit reader goes through AsyncTextReader and creates a full
// message string, then Signature.Parse and CommitRecord split that string into
// more strings. That path is kept for detail/checkup consumers because those
// callers genuinely need body/tree/committer identity. The browse store needs
// only a small header subset, so reading the full object text first would make
// the direct loader pay for fields it immediately discards.
//
// This parser reads the decompressed commit bytes once, walks the header lines
// as UTF-8 spans, and constructs only the fields listed in CommitHeader. It
// does not retain the message body, tree root, or committer identity. The
// parsing rules intentionally mirror RepositoryAccessor.ReadCommitAsync:
//
//   * line splitting is on LF, first SP separates key and operand;
//   * an empty line terminates the header block;
//   * "tree", "parent", "author" and "committer" are recognized, other keys
//     are ignored;
//   * author/committer signatures are delegated to the existing Signature
//     parser so legacy tokenization and timezone rules stay bit-for-bit equal;
//   * subject uses Utilities.CrackGitMessage's trim/newline replacement rule.
//
// Exact parity matters. The direct loader must produce the same CommitStore
// columns and the same Kahn ordering as the CommitRecord path for the same
// window (D34/D35/D37). R-9 is the guard here: malformed headers and partial
// reads throw instead of yielding a default/empty header, and R-17's missing
// parent handling remains the caller's responsibility because an omitted
// parent header is indistinguishable from a parent outside the window until
// CommitStoreLoader classifies the edge.
//
// Deliberate boundary for this first direct-loader step: signature tokens are
// still turned into a small temporary string and passed to Signature.Parse.
// The expensive part removed here is the full message string and the
// Commit/CommitRecord object graph; signature strings are transient and are
// not retained by CommitStore. A later optimization can replace this helper
// with a byte-span parser if profiling shows signature decoding dominates;
// changing it now would duplicate a tricky legacy parser only for a small
// per-commit allocation.
//
// Algorithm, in order:
//
//   1. Scan bytes from the start, stopping at the first LF that terminates an
//      empty line. Every non-empty line is split at its first SP into a key
//      and an operand.
//   2. Remember tree/author/committer presence as flags. The tree address is
//      validated but not stored; author identity/time is kept because
//      CommitStore has an AuthorId column; committer time is kept because the
//      track/star projections use it.
//   3. Accumulate every parent address in original commit order. Parent
//      absence or presence is NOT decided here: the parent may be outside the
//      browse window, so only the caller's CommitStoreLoader can assign
//      Boundary versus Missing (R-17).
//   4. Treat the bytes after the blank line as the message. Only the subject
//      is derived; the body is deliberately never decoded as a whole string.
//   5. Require tree, author and committer exactly like ReadCommitAsync. If any
//      is missing, throw Step=3 rather than returning a partially filled
//      header. This is the direct path's R-9 failure boundary.
//
// Error mapping is intentionally the same as the old full parser so callers
// that catch InvalidDataException keep the same Step=1/Step=2/Step=3 shape:
//   Step=1  object ended before the blank header separator;
//   Step=2  a header line had no SP separator;
//   Step=3  tree, author or committer was absent.
//
// The parser is stateless and has no cache of its own. It receives one pooled
// object buffer and writes zero states that outlive the returned value except
// the small arrays/strings that CommitHeader owns. The direct loader releases
// those strings into its arena and drops the header, so a browse window never
// retains the full message text or one managed object per row.
internal static class CommitHeaderParser
{
    private const byte Lf = (byte)'\n';
    private const byte Space = (byte)' ';

    /// <summary>
    /// Parses one decompressed commit object into the lean browse header.
    /// </summary>
    // Parse one commit's header block. The method deliberately works on the
    // whole object slice so tree, parents and both signatures can be validated
    // in one sequential pass without seeking or re-reading.
    public static CommitHeader Parse(
        ContentAddress sha,
        ReadOnlySpan<byte> content)
    {
        // Presence flags are separate from the parsed values because an OID or
        // timestamp can legitimately be the default value. The old reader used
        // nullable locals for the same reason; flags keep the checks cheap and
        // make the required-fields failure explicit below.
        var hasTree = false;
        var hasAuthor = false;
        var hasCommitter = false;
        var parents = new List<ContentAddress>(2);

        // Author identity is retained; committer identity is not. Timestamps
        // keep the raw seconds/offset pair instead of a DateTimeOffset so the
        // loader can write the hot columns without a round trip through local
        // calendar math. R-24 keeps seconds in long and offsets in short.
        string? authorName = null;
        string? authorEmail = null;
        long authorSeconds = 0;
        short authorOffsetMinutes = 0;
        long committerSeconds = 0;
        short committerOffsetMinutes = 0;

        // Walk header lines until the empty line. The scan uses byte indices and
        // never decodes the line, so an unrelated header with a huge value
        // (for example a long mergetag or gpgsig block) is skipped without
        // creating a string for it.
        var index = 0;
        while (true)
        {
            // Existing ParseContentBodyAsync throws Step=1 when the object ends
            // before the blank header-terminating line. Keep the same failure
            // boundary so a truncated object cannot be mistaken for a commit
            // with an empty message (R-9).
            if (index >= content.Length)
            {
                throw InvalidHeader(1);
            }

            var lineStart = index;
            while (index < content.Length && content[index] != Lf)
            {
                index++;
            }

            if (index >= content.Length)
            {
                throw InvalidHeader(1);
            }

            var lineLength = index - lineStart;
            index++; // consume LF

            if (lineLength == 0)
            {
                // Blank line: the message starts immediately after it. The
                // message bytes themselves are not retained unless subject
                // extraction needs a temporary normalization buffer.
                break;
            }

            var line = content.Slice(lineStart, lineLength);

            // Mirror `line.IndexOf(' ')`: tabs and other separators are not
            // header separator candidates in the old parser. A line without a
            // space is a structural error (Step=2), not a skipped header.
            var separatorIndex = line.IndexOf(Space);
            if (separatorIndex < 0)
            {
                throw InvalidHeader(2);
            }

            var key = line.Slice(0, separatorIndex);
            var operand = line.Slice(separatorIndex + 1);

            // ASCII keys are compared as bytes. Unknown headers are ignored,
            // matching the old switch without materializing their operand. The
            // recognized set is the minimum needed for the browse columns;
            // tree is validated only to preserve structural checks.
            if (key.SequenceEqual("tree"u8))
            {
                // The tree id is not stored by CommitStore, but it is still
                // parsed and required. Dropping this validation would accept a
                // malformed object and then silently report a valid commit
                // row (R-9).
                if (!ContentAddress.TryParse(operand, out _))
                {
                    throw new ArgumentException("Invalid ContentAddress string.");
                }

                hasTree = true;
            }
            else if (key.SequenceEqual("parent"u8))
            {
                if (!ContentAddress.TryParse(operand, out var parent))
                {
                    throw new ArgumentException("Invalid ContentAddress string.");
                }

                parents.Add(parent);
            }
            else if (key.SequenceEqual("author"u8))
            {
                DecodeSignature(
                    operand,
                    out authorName,
                    out authorEmail,
                    out authorSeconds,
                    out authorOffsetMinutes);
                hasAuthor = true;
            }
            else if (key.SequenceEqual("committer"u8))
            {
                // Committer identity is a detail field. Only the timestamp is
                // needed by the browse store, but the signature still goes
                // through the same parser/validation as the full reader.
                DecodeSignature(
                    operand,
                    out _,
                    out _,
                    out committerSeconds,
                    out committerOffsetMinutes);
                hasCommitter = true;
            }
        }

        // Same required-field rule as ReadCommitAsync. A malformed repository
        // must fail visibly rather than produce a row with a default tree/date
        // that looks like real history (R-9).
        if (!hasTree || !hasAuthor || !hasCommitter)
        {
            throw InvalidHeader(3);
        }

        // The blank separator consumed its LF; the remaining slice is exactly
        // the message body's bytes. Only its subject prefix is materialized.
        var subject = ExtractSubject(content.Slice(index));
        return new CommitHeader(
            sha,
            parents.ToArray(),
            authorName ?? string.Empty,
            authorEmail,
            authorSeconds,
            authorOffsetMinutes,
            committerSeconds,
            committerOffsetMinutes,
            subject);
    }

    // Delegates to Signature.Parse instead of maintaining a second signature
    // tokenizer. This keeps the direct path bit-for-bit compatible with the
    // old record path for multi-space names, emailless signatures and the
    // existing timezone combination rule. The only costs are a small temporary
    // string for this one header line and the Signature's own strings; neither
    // is retained after the loader appends the row into its arena.
    private static void DecodeSignature(
        ReadOnlySpan<byte> operand,
        out string? name,
        out string? email,
        out long seconds,
        out short offsetMinutes)
    {
        var signature = Signature.Parse(Utilities.UTF8.GetString(operand));
        name = signature.Name;
        email = signature.MailAddress;
        seconds = signature.Date.ToUnixTimeSeconds();
        offsetMinutes = checked((short)(int)signature.Date.Offset.TotalMinutes);
    }

    // Mirrors Utilities.CrackGitMessage for the subject only. The message is
    // split at the first LF-LF; the prefix is trimmed of leading/trailing LF and
    // every remaining LF becomes a space. Keeping this in-place (apart from a
    // pool buffer when the subject spans multiple lines) avoids materializing a
    // full message string just to discard its body.
    private static string ExtractSubject(ReadOnlySpan<byte> message)
    {
        // Find the first blank line in the message. CrackGitMessage searches
        // for the two-character sequence LF-LF, so the same byte sequence is
        // used here; searching `message` twice is not needed.
        var blankLineIndex = -1;
        for (var i = 0; i + 1 < message.Length; i++)
        {
            if (message[i] == Lf && message[i + 1] == Lf)
            {
                blankLineIndex = i;
                break;
            }
        }

        // Trim only LF, exactly like string.Trim('\n'). CR or spaces are not
        // trimmed here because CrackGitMessage does not trim them either.
        var subject = blankLineIndex >= 0
            ? message.Slice(0, blankLineIndex)
            : message;

        var start = 0;
        var end = subject.Length;
        while (start < end && subject[start] == Lf)
        {
            start++;
        }

        while (end > start && subject[end - 1] == Lf)
        {
            end--;
        }

        var trimmed = subject.Slice(start, end - start);

        // The common case is a single-line subject: no replacement buffer is
        // needed. Multi-line subjects use a pooled temporary because LF must
        // become SP before UTF-8 decoding; this is still cheaper than
        // materializing the whole message string.
        var hasInnerLf = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == Lf)
            {
                hasInnerLf = true;
                break;
            }
        }

        if (!hasInnerLf)
        {
            return Utilities.UTF8.GetString(trimmed);
        }

        // LF is a single-byte ASCII value, so replacing it with SP is safe on
        // raw UTF-8 bytes and cannot corrupt a multibyte sequence.
        var rented = ArrayPool<byte>.Shared.Rent(trimmed.Length);
        try
        {
            for (var i = 0; i < trimmed.Length; i++)
            {
                rented[i] = trimmed[i] == Lf ? Space : trimmed[i];
            }

            return Utilities.UTF8.GetString(rented.AsSpan(0, trimmed.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // Keep the old parser's invalid-data shape. The direct header path does not
    // turn a structural failure into an empty header, because an empty header
    // would later look like a valid commit row with zero parents (R-9/R-17).
    private static InvalidDataException InvalidHeader(int step) =>
        new($"Invalid commit object format: Step={step}");
}
