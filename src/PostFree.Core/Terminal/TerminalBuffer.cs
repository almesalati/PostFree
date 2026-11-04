namespace PostFree.Core.Terminal;

/// <summary>
/// The screen plus its scrollback as one ring of rows: the last <see cref="Rows"/> lines are the screen, the ones before them the
/// history (oldest first). Scrolling the whole screen up moves the ring's start, reusing the oldest row once the history is full,
/// so steady output allocates nothing. The alternate screen is a buffer without history.
/// </summary>
public sealed class TerminalBuffer
{
    TerminalRow?[] _ring;
    int _start, _count;

    internal TerminalBuffer(int columns, int rows, int scrollback)
    {
        (Columns, Rows, ScrollbackCapacity) = (columns, rows, Math.Max(0, scrollback));
        _ring = new TerminalRow?[rows + ScrollbackCapacity];
        for (var i = 0; i < rows; i++) _ring[i] = new TerminalRow(columns, default);
        _count = rows;
    }

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int ScrollbackCapacity { get; }

    /// <summary>Lines above the screen.</summary>
    public int ScrollbackCount => _count - Rows;

    /// <summary>History and screen lines.</summary>
    public int LineCount => _count;

    /// <summary>
    /// Lines that ever fell off the top of the history. A line's absolute number (<see cref="Dropped"/> + its index) stays the same
    /// while it is kept, so selections and find results survive more output.
    /// </summary>
    public long Dropped { get; private set; }

    /// <summary>Lines pushed into the history so far (dropped ones included): grows by one per line scrolled off the screen.</summary>
    public long Pushed => Dropped + ScrollbackCount;

    /// <summary>A screen row, 0 at the top.</summary>
    public TerminalRow this[int y] => _ring[Slot(_count - Rows + y)]!;

    /// <summary>A line by index, 0 the oldest in the history, <see cref="LineCount"/> - 1 the bottom screen row.</summary>
    public TerminalRow Line(int index) => _ring[Slot(index)]!;

    int Slot(int index) => (_start + index) % _ring.Length;

    /// <summary>Saved cursor of this screen (DECSC, mode 1048/1049).</summary>
    internal SavedCursor? Saved { get; set; }

    /// <summary>Scrolls the whole screen up by <paramref name="n"/>: the top rows go into the history (or away, without one).</summary>
    internal void PushLines(int n, in TerminalCell blank)
    {
        for (var i = 0; i < n; i++)
        {
            TerminalRow row;
            if (_count < _ring.Length)
            {
                var slot = Slot(_count);
                row = _ring[slot] ??= new TerminalRow(Columns, blank);
                _count++;
            }
            else
            {
                row = _ring[_start]!; // the oldest line becomes the new bottom row
                _start = (_start + 1) % _ring.Length;
                Dropped++;
            }
            if (row.Cells.Length < Columns) row.Cells = new TerminalCell[Columns];
            row.Clear(blank);
        }
    }

    /// <summary>Scrolls screen rows <paramref name="top"/>..<paramref name="bottom"/> up (n &gt; 0) or down (n &lt; 0), blank rows coming in; nothing reaches the history.</summary>
    internal void Rotate(int top, int bottom, int n, in TerminalCell blank)
    {
        var height = bottom - top + 1;
        if (height <= 0 || n == 0) return;
        var count = Math.Min(Math.Abs(n), height);
        var baseIndex = _count - Rows;
        for (var k = 0; k < count; k++)
        {
            if (n > 0)
            {
                var first = _ring[Slot(baseIndex + top)]!;
                for (var y = top; y < bottom; y++) _ring[Slot(baseIndex + y)] = _ring[Slot(baseIndex + y + 1)];
                _ring[Slot(baseIndex + bottom)] = first;
                first.Clear(blank);
            }
            else
            {
                var last = _ring[Slot(baseIndex + bottom)]!;
                for (var y = bottom; y > top; y--) _ring[Slot(baseIndex + y)] = _ring[Slot(baseIndex + y - 1)];
                _ring[Slot(baseIndex + top)] = last;
                last.Clear(blank);
            }
        }
        // Every row in the region now shows other text: bump the ones that only moved, so a view keyed by position redraws them.
        for (var y = top; y <= bottom; y++) this[y].Version++;
    }

    internal void ClearScrollback()
    {
        if (ScrollbackCount == 0) return;
        var screen = new TerminalRow[Rows];
        for (var y = 0; y < Rows; y++) screen[y] = this[y];
        Dropped += ScrollbackCount;
        Array.Clear(_ring);
        screen.CopyTo(_ring, 0);
        (_start, _count) = (0, Rows);
    }

    /// <summary>
    /// New size, no reflow: screen rows are cut or padded to the width; fewer rows drop the lines below the cursor first, then move
    /// the top ones into the history; more rows bring history lines back (or add blank ones). Returns the cursor's new row. History
    /// rows keep their cells (readers stop at <see cref="TerminalRow.Cells"/>' length), so a resize costs the screen, not the history.
    /// </summary>
    internal int Resize(int columns, int rows, int cursorY, in TerminalCell blank)
    {
        if (rows != Rows)
        {
            List<TerminalRow> lines = new(_count + Math.Max(0, rows - Rows));
            for (var i = 0; i < _count; i++) lines.Add(Line(i));
            if (rows < Rows)
            {
                var d = Rows - rows;
                var trim = Math.Min(d, Math.Max(0, Rows - 1 - cursorY));
                lines.RemoveRange(lines.Count - trim, trim);
                cursorY -= d - trim;
            }
            else
            {
                var d = rows - Rows;
                var pull = Math.Min(d, ScrollbackCount);
                cursorY += pull;
                for (var i = 0; i < d - pull; i++) lines.Add(new TerminalRow(columns, blank));
            }
            _ring = new TerminalRow?[rows + ScrollbackCapacity];
            var keep = Math.Min(lines.Count, _ring.Length);
            Dropped += lines.Count - keep;
            for (var i = 0; i < keep; i++) _ring[i] = lines[lines.Count - keep + i];
            (_start, _count) = (0, keep);
        }
        (Columns, Rows) = (columns, rows);
        for (var y = 0; y < rows; y++)
        {
            var row = this[y];
            Fit(row, columns, blank);
            row.Version++;
        }
        return Math.Clamp(cursorY, 0, rows - 1);
    }
    static void Fit(TerminalRow row, int columns, in TerminalCell blank)
    {
        var cells = row.Cells;
        if (cells.Length < columns)
        {
            var old = cells.Length;
            Array.Resize(ref cells, columns);
            Array.Fill(cells, blank, old, columns - old);
            row.Cells = cells;
        }
        else if (cells.Length > columns)
        {
            Array.Fill(cells, blank, columns, cells.Length - columns); // a later widening shows blanks, not stale text
            if ((cells[columns - 1].Flags & CellFlags.Wide) != 0) cells[columns - 1] = blank; // its other half is cut off
        }
    }
}

/// <summary>DECSC state: position, pen, pending wrap, origin mode and character sets.</summary>
internal sealed record SavedCursor(int X, int Y, TerminalCell Pen, bool WrapPending, bool Origin, bool G0Graphics, bool G1Graphics, bool ShiftOut);
