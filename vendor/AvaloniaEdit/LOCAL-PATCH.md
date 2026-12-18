# Local AvaloniaEdit patch

This source is based on AvaloniaUI/AvaloniaEdit tag `12.0.0` (commit `86fdebec`).
The package license is MIT; see `LICENSE`.

`src/AvaloniaEdit/Editing/SelectionMouseHandler.cs` changes the selection drag call
from `Caret.BringCaretToView(5.0)` to `Caret.BringCaretToView()`. The extra margin
can cause a horizontal scroll offset loop when dragging the selection beyond the
right edge of the editor. The upstream issue and reproduction are documented at
https://github.com/AvaloniaUI/AvaloniaEdit/issues/606.

`Directory.Build.props` omits SourceLink because it is not needed to compile the
vendored editor and the upstream pinned SourceLink task currently triggers the
repository's warnings-as-errors vulnerability audit.
