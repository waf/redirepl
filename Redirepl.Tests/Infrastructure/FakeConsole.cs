using System.Text;
using PrettyPrompt.Consoles;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// An <see cref="IConsole"/> that replays a scripted keystroke sequence, so the real PrettyPrompt
/// loop can be driven in a test (DESIGN.md §12 notes the injectable console).
/// </summary>
public sealed class FakeConsole : IConsole
{
    /// <summary>Scripted key presses; a null entry is a "discard the output so far" marker.</summary>
    private readonly Queue<ConsoleKeyInfo?> _keys = new();

    private readonly StringBuilder _output = new();

    /// <summary>Never raised: the scripted session has no real Ctrl+C.</summary>
#pragma warning disable CS0067
    public event ConsoleCancelEventHandler? CancelKeyPress;
#pragma warning restore CS0067

    public int CursorTop => 0;

    public int BufferWidth => 120;

    public int WindowHeight => 30;

    public int WindowTop => 0;

        // Must be false: PrettyPrompt treats a burst of available keys as pasted text, which would
    // insert Enter literally instead of submitting the line.
    public bool KeyAvailable => false;

    public bool IsErrorRedirected => true;

    public bool CaptureControlC { get; set; }

    /// <summary>Everything PrettyPrompt rendered, ANSI escapes included.</summary>
    public string Output => _output.ToString();

    /// <summary>
    /// Queues a line of text and the key presses needed to run it, whether or not the completion
    /// list is open.
    /// </summary>
    /// <remarks>
    /// Enter commits the selected completion when the list is open, so a command typed in full
    /// needs a second Enter to submit. Two presses is deterministic either way: if the list was
    /// closed, the first Enter submits and the second submits a blank line, which is a no-op.
    /// </remarks>
    public FakeConsole SubmitLine(string text)
    {
        Type(text);
        return PressEnter().PressEnter();
    }

    public FakeConsole PressEnter() =>
        Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));

    public FakeConsole Type(string text)
    {
        foreach (char c in text)
        {
            _keys.Enqueue(new ConsoleKeyInfo(c, CharToKey(c), shift: char.IsUpper(c), alt: false, control: false));
        }

        return this;
    }

    public FakeConsole Press(ConsoleKeyInfo key)
    {
        _keys.Enqueue(key);
        return this;
    }

    /// <summary>
    /// Queues a marker that discards <see cref="Output"/>, so an assertion can be scoped to what
    /// the keys after it draw. The prompt renders each key before asking for the next, so
    /// everything the preceding keys drew is already captured when the marker is reached.
    /// </summary>
    public FakeConsole ClearOutput()
    {
        _keys.Enqueue(null);
        return this;
    }

    /// <summary>Queues Ctrl+D, which redirepl binds to "exit on an empty line".</summary>
    public FakeConsole PressCtrlD() =>
        Press(new ConsoleKeyInfo('\u0004', ConsoleKey.D, shift: false, alt: false, control: true));

    /// <summary>How many scripted keys the prompt consumed, for diagnostics.</summary>
    public int KeysRead { get; private set; }

    public ConsoleKeyInfo ReadKey(bool intercept)
    {
        while (_keys.Count > 0)
        {
            if (_keys.Dequeue() is not { } key)
            {
                _output.Clear();
                continue;
            }

            KeysRead++;
            return key;
        }

        throw new InvalidOperationException(
            $"The scripted key sequence ran out after {KeysRead} keys. Console output so far:\n{Output}");
    }

    private static ConsoleKey CharToKey(char c) => c switch
    {
        >= 'a' and <= 'z' => ConsoleKey.A + (c - 'a'),
        >= 'A' and <= 'Z' => ConsoleKey.A + (c - 'A'),
        >= '0' and <= '9' => ConsoleKey.D0 + (c - '0'),
        ' ' => ConsoleKey.Spacebar,
        _ => ConsoleKey.Oem1,
    };

    public void Write(string? value) => _output.Append(value);

    public void WriteLine(string? value) => _output.Append(value).Append('\n');

    public void WriteError(string? value) => _output.Append(value);

    public void WriteErrorLine(string? value) => _output.Append(value).Append('\n');

    public void Write(ReadOnlySpan<char> value) => _output.Append(value);

    public void WriteLine(ReadOnlySpan<char> value) => _output.Append(value).Append('\n');

    public void WriteError(ReadOnlySpan<char> value) => _output.Append(value);

    public void WriteErrorLine(ReadOnlySpan<char> value) => _output.Append(value).Append('\n');

    public void Write(StringBuilder value, bool hideCursor = false) => _output.Append(value);

    public void WriteLine(StringBuilder value, bool hideCursor = false) => _output.Append(value).Append('\n');

    public void WriteError(StringBuilder value, bool hideCursor = false) => _output.Append(value);

    public void WriteErrorLine(StringBuilder value, bool hideCursor = false) => _output.Append(value).Append('\n');

    public void Clear() => _output.Clear();

    public void ShowCursor()
    {
    }

    public void HideCursor()
    {
    }

    public void InitVirtualTerminalProcessing()
    {
    }

    public void SetNewlineAutoReturn(bool enabled)
    {
    }

    public void SetModifyOtherKeys(bool enabled)
    {
    }
}
