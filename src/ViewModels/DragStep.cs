namespace HandPegApp.ViewModels;

/// <summary>
/// Defers a drag's Undo step to its first actual change: Thumbs report DragStarted on press, and a select-only press (or a
/// double-click's first press) must not leave an empty step that makes Ctrl+Z appear to do nothing.
/// </summary>
internal sealed class DragStep(MainViewModel viewModel, string what)
{
    private bool _taken;

    /// <summary>Arms the step: the next change opens it.</summary>
    public void Pressed() => _taken = false;

    /// <summary>Called before each drag change; the first one opens the Undo step.</summary>
    public void Changing()
    {
        if (_taken)
            return;

        _taken = true;
        viewModel.Checkpoint(what);
    }
}
