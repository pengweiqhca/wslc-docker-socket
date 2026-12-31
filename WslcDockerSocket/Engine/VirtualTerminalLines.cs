namespace WslcDockerSocket.Engine;

using System.Globalization;
using System.Text;

/// <summary>
/// Turns terminal output back into lines. A terminal program redraws a line in place with cursor movements, so the
/// text is applied to a screen buffer and a line is reported when the cursor leaves it or the frame ends, each time
/// its content changed. Only the sequences a Windows pseudo console emits for line output are understood; colors and
/// modes are ignored.
/// </summary>
internal sealed class VirtualTerminalLines(Action<string> onLine)
{
    private enum State
    {
        Text,
        Escape,
        ControlSequence,
        OperatingSystemCommand,
    }

    private readonly List<Row> _rows = [new()];
    private readonly StringBuilder _parameters = new();
    private State _state;
    private int _row;
    private int _column;
    private bool _changed;

    public void Write(ReadOnlySpan<char> output)
    {
        // The state is kept between calls because a read can end in the middle of a sequence.
        foreach (var character in output) Process(character);
    }

    /// <summary>Reports the line still being written when the output ends.</summary>
    public void Complete() => Report();

    private void Process(char character)
    {
        switch (_state)
        {
            case State.Escape:
                _state = character switch
                {
                    '[' => State.ControlSequence,
                    ']' => State.OperatingSystemCommand,
                    _ => State.Text,
                };
                _parameters.Clear();
                return;
            case State.ControlSequence:
                if (character is >= '@' and <= '~')
                {
                    _state = State.Text;
                    Execute(character);
                }
                else
                {
                    _parameters.Append(character);
                }

                return;
            case State.OperatingSystemCommand:
                // Terminated by BEL, or by ESC followed by a backslash that the escape state then swallows.
                if (character == '\a') _state = State.Text;
                else if (character == '\u001b') _state = State.Escape;
                return;
        }

        switch (character)
        {
            case '\u001b':
                _state = State.Escape;
                break;
            case '\r':
                _column = 0;
                break;
            case '\n':
                MoveTo(_row + 1);
                break;
            case '\b':
                _column = Math.Max(0, _column - 1);
                break;
            default:
                if (!char.IsControl(character)) Put(character);
                break;
        }
    }

    private void Execute(char command)
    {
        var parameters = _parameters.ToString();
        if (parameters.StartsWith('?'))
        {
            // Showing the cursor again is how a frame ends.
            if (command == 'h' && parameters == "?25") Report();
            return;
        }

        var separator = parameters.IndexOf(';');
        var first = Number(separator < 0 ? parameters : parameters[..separator]);
        var count = Math.Max(first, 1);
        switch (command)
        {
            case 'H' or 'f':
                MoveTo(count - 1);
                _column = separator < 0 ? 0 : Math.Max(Number(parameters[(separator + 1)..]), 1) - 1;
                break;
            case 'A':
                MoveTo(_row - count);
                break;
            case 'B':
                MoveTo(_row + count);
                break;
            case 'C':
                _column += count;
                break;
            case 'D':
                _column = Math.Max(0, _column - count);
                break;
            case 'G':
                _column = count - 1;
                break;
            case 'X':
                Erase(_column, count);
                break;
            case 'K':
                if (first == 0) Erase(_column, int.MaxValue);
                else if (first == 1) Erase(0, _column + 1);
                else Erase(0, int.MaxValue);
                break;
            case 'J' when first == 2:
                Report();
                _rows.Clear();
                _rows.Add(new Row());
                while (_rows.Count <= _row) _rows.Add(new Row());
                break;
        }
    }

    private static int Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private void MoveTo(int row)
    {
        row = Math.Max(0, row);
        if (row == _row) return;
        Report();
        _row = row;
        while (_rows.Count <= _row) _rows.Add(new Row());
    }

    private void Put(char character)
    {
        var text = _rows[_row].Text;
        if (_column >= text.Length)
        {
            text.Append(' ', _column - text.Length).Append(character);
        }
        else
        {
            text[_column] = character;
        }

        _column++;
        _changed = true;
    }

    private void Erase(int start, int count)
    {
        var text = _rows[_row].Text;
        var end = (int)Math.Min(text.Length, (long)start + count);
        for (var index = start; index < end; index++) text[index] = ' ';
        _changed = true;
    }

    private void Report()
    {
        if (!_changed) return;
        _changed = false;
        var row = _rows[_row];
        var text = row.Text.ToString().TrimEnd();
        if (text.Length == 0 || text == row.Reported) return;
        row.Reported = text;
        onLine(text);
    }

    private sealed class Row
    {
        public StringBuilder Text { get; } = new();

        public string? Reported { get; set; }
    }
}
