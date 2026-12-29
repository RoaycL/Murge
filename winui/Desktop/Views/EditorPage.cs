namespace Client.Views;

// A page can have several independent save buttons. Compare the current fields
// with each group's last successful save, including incomplete or invalid input.
internal sealed class EditGroup
{
    private readonly List<Func<object?>> _fields = [];
    private readonly List<object?> _saved = [];

    internal void Watch(Func<object?> field)
    {
        _fields.Add(field);
        _saved.Add(field());
    }

    internal bool Changed => !_fields.Select(read => read()).SequenceEqual(_saved);

    internal void AcceptCurrent()
    {
        for (int i = 0; i < _fields.Count; i++) _saved[i] = _fields[i]();
        Ui.Window.ResumePendingActions();
    }

    // Capture before the IPC call so edits made during the save remain unsaved.
    internal Action Checkpoint()
    {
        var submitted = _fields.Select(read => read()).ToArray();
        return () =>
        {
            _saved.Clear();
            _saved.AddRange(submitted);
            Ui.Window.ResumePendingActions();
        };
    }
}

internal abstract partial class EditorPage : NativePage
{
    private readonly List<EditGroup> _groups = [];
    internal bool HasUnsavedChanges => _groups.Any(group => group.Changed);

    internal EditGroup Track()
    {
        var group = new EditGroup();
        _groups.Add(group);
        return group;
    }

    protected void ResetEditors()
    {
        _groups.Clear();
        Body.Children.Clear();
    }
}
