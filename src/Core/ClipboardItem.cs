namespace CurrenteCalamo;

// An item can carry several representations of the same copy operation.
internal sealed record ClipboardPart(string MimeType, ReadOnlyMemory<byte> Data);
internal sealed record ClipboardItem(IReadOnlyList<ClipboardPart> Parts);
