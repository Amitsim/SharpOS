using SharpKernel.Abi;

namespace SharpOS;

public unsafe struct LineEditor
{
    public const int HistoryDepth = 16;
    public const int Changed = 1;
    public const int Done = 2;
    public const int EndOfInput = 3;

    private byte* _line;
    private byte* _draft;
    private byte* _history;
    private int _capacity;
    private int _length;
    private int _cursor;
    private int _draftLength;
    private int _historyCount;
    private int _historyNext;
    private int _browseOffset;
    private int _shownLength;
    private int _shownCursor;

    public static int StorageBytes(int capacity) => capacity * (HistoryDepth + 2);

    public readonly byte* Text => _line;
    public readonly int Length => _length;
    public readonly int Cursor => _cursor;

    public void Initialize(byte* storage, int capacity)
    {
        _line = storage;
        _draft = storage + capacity;
        _history = storage + 2 * capacity;
        _capacity = capacity;
        _historyCount = 0;
        _historyNext = 0;
        Begin();
    }

    public void Begin()
    {
        _length = 0;
        _cursor = 0;
        _draftLength = 0;
        _browseOffset = 0;
        _shownLength = 0;
        _shownCursor = 0;
        _line[0] = 0;
    }

    public int Handle(uint key, uint modifiers)
    {
        if ((modifiers & InputModifiers.Control) != 0) return HandleControl(key);

        if (key == (uint)'\n') { Commit(); return Done; }
        if (key == (uint)'\b') return Backspace();
        if (key == InputKey.Delete) { if (_cursor >= _length) return 0; RemoveAt(_cursor); return Changed; }
        if (key == InputKey.Left) { if (_cursor == 0) return 0; _cursor--; return Changed; }
        if (key == InputKey.Right) { if (_cursor >= _length) return 0; _cursor++; return Changed; }
        if (key == InputKey.Home) return MoveTo(0);
        if (key == InputKey.End) return MoveTo(_length);
        if (key == InputKey.Up) return BrowseOlder();
        if (key == InputKey.Down) return BrowseNewer();
        if (key >= 0x20 && key < 0x7F) return Insert((byte)key);
        return 0;
    }

    private int HandleControl(uint key)
    {
        if (key == (uint)'a') return MoveTo(0);
        if (key == (uint)'e') return MoveTo(_length);
        if (key == (uint)'d') return _length == 0 ? EndOfInput : 0;

        if (key == (uint)'u')
        {
            if (_cursor == 0) return 0;
            for (int i = _cursor; i <= _length; i++) _line[i - _cursor] = _line[i];
            _length -= _cursor;
            _cursor = 0;
            return Changed;
        }

        if (key == (uint)'k')
        {
            if (_cursor >= _length) return 0;
            _length = _cursor;
            _line[_length] = 0;
            return Changed;
        }

        return 0;
    }

    private int MoveTo(int position)
    {
        if (_cursor == position) return 0;
        _cursor = position;
        return Changed;
    }

    private int Insert(byte ch)
    {
        if (_length >= _capacity - 1) return 0;
        for (int i = _length; i >= _cursor; i--) _line[i + 1] = _line[i];
        _line[_cursor++] = ch;
        _length++;
        return Changed;
    }

    private int Backspace()
    {
        if (_cursor == 0) return 0;
        RemoveAt(_cursor - 1);
        _cursor--;
        return Changed;
    }

    private void RemoveAt(int index)
    {
        for (int i = index; i < _length; i++) _line[i] = _line[i + 1];
        _length--;
    }

    private readonly byte* GetHistoryEntry(int stepsBack)
    {
        int index = (_historyNext - stepsBack) % HistoryDepth;
        if (index < 0) index += HistoryDepth;
        return _history + index * _capacity;
    }

    private void LoadLine(byte* source)
    {
        int count = 0;
        while (source[count] != 0 && count < _capacity - 1) { _line[count] = source[count]; count++; }
        _line[count] = 0;
        _length = count;
        _cursor = count;
    }

    private int BrowseOlder()
    {
        if (_browseOffset >= _historyCount) return 0;
        if (_browseOffset == 0)
        {
            for (int i = 0; i <= _length; i++) _draft[i] = _line[i];
            _draftLength = _length;
        }
        _browseOffset++;
        LoadLine(GetHistoryEntry(_browseOffset));
        return Changed;
    }

    private int BrowseNewer()
    {
        if (_browseOffset == 0) return 0;
        _browseOffset--;
        LoadLine(_browseOffset == 0 ? _draft : GetHistoryEntry(_browseOffset));
        return Changed;
    }

    private void Commit()
    {
        _line[_length] = 0;
        _cursor = _length;
        _browseOffset = 0;
        if (_length == 0) return;

        if (_historyCount > 0)
        {
            byte* latest = GetHistoryEntry(1);
            int i = 0;
            while (latest[i] != 0 && latest[i] == _line[i]) i++;
            if (latest[i] == 0 && _line[i] == 0) return;
        }

        byte* slot = _history + _historyNext * _capacity;
        for (int i = 0; i <= _length; i++) slot[i] = _line[i];
        _historyNext = (_historyNext + 1) % HistoryDepth;
        if (_historyCount < HistoryDepth) _historyCount++;
    }

    public void AppendRedraw(ref TextBuffer buffer)
    {
        for (int i = 0; i < _shownCursor; i++) buffer.AppendChar((byte)'\b');
        for (int i = 0; i < _length; i++) buffer.AppendChar(_line[i]);

        int position = _length;
        for (int i = _length; i < _shownLength; i++) { buffer.AppendChar((byte)' '); position++; }
        for (int i = _cursor; i < position; i++) buffer.AppendChar((byte)'\b');

        _shownLength = _length;
        _shownCursor = _cursor;
    }
}
