namespace Nothing;

internal sealed class ThinkTagStream(Action<bool, string> emit)
{
    private bool _thinking;
    private bool _closed;
    private string _pending = "";

    public void Append(string text)
    {
        text = _pending + text;
        _pending = "";
        while (text.Length > 0 && !_closed)
        {
            string tag = _thinking ? "</think>" : "<think>";
            int marker = text.IndexOf(tag, StringComparison.Ordinal);
            if (marker >= 0)
            {
                if (marker > 0) emit(_thinking, text[..marker]);
                _closed = _thinking;
                _thinking = !_thinking;
                text = text[(marker + tag.Length)..];
                continue;
            }

            // Hold only a suffix that might complete a tag in the next event.
            int suffix = Math.Min(text.Length, tag.Length - 1);
            while (suffix > 0 && !tag.AsSpan().StartsWith(text.AsSpan(text.Length - suffix), StringComparison.Ordinal))
                suffix--;
            int emitLength = text.Length - suffix;
            if (emitLength > 0) emit(_thinking, text[..emitLength]);
            _pending = text[emitLength..];
            return;
        }
        if (text.Length > 0) emit(false, text);
    }

    public void Flush()
    {
        if (_pending.Length > 0) emit(_thinking, _pending);
        _pending = "";
    }
}
