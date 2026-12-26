using System;
using System.Windows.Input;

namespace Flow.Launcher.Helper;

internal sealed class ImeCompositionTracker
{
    private long _generation;

    public bool IsComposing { get; private set; }
    public bool PendingSyncAfterCommit { get; private set; }
    public long Generation => _generation;

    public void OnPreviewTextInputStart(string compositionText)
    {
        var composing = !string.IsNullOrEmpty(compositionText);
        if (composing != IsComposing)
        {
            _generation++;
        }

        IsComposing = composing;
        if (IsComposing)
        {
            PendingSyncAfterCommit = false;
        }
    }

    public bool OnPreviewTextInputUpdate(string compositionText)
    {
        var wasComposing = IsComposing;
        IsComposing = !string.IsNullOrEmpty(compositionText);
        if (!wasComposing && IsComposing)
        {
            _generation++;
            PendingSyncAfterCommit = false;
            return false;
        }

        if (wasComposing && !IsComposing)
        {
            _generation++;
            PendingSyncAfterCommit = true;
            return true;
        }

        return false;
    }

    public void OnPreviewTextInput()
    {
        var wasComposing = IsComposing;
        IsComposing = false;
        if (wasComposing)
        {
            _generation++;
            PendingSyncAfterCommit = true;
        }
    }

    public bool OnTextChanged()
    {
        if (IsComposing)
        {
            return false;
        }

        PendingSyncAfterCommit = false;
        return true;
    }

    public bool OnTextInput(string textBoxText, string viewModelQueryText)
    {
        var shouldSync = (IsComposing || PendingSyncAfterCommit)
            && !string.Equals(textBoxText, viewModelQueryText, StringComparison.Ordinal);
        IsComposing = false;
        PendingSyncAfterCommit = false;
        _generation++;
        return shouldSync;
    }

    public bool OnCompositionEndedExternally(string textBoxText, string viewModelQueryText, long? expectedGeneration = null)
    {
        if (expectedGeneration.HasValue && expectedGeneration.Value != _generation)
        {
            return false;
        }

        var wasActive = IsComposing || PendingSyncAfterCommit;
        IsComposing = false;
        PendingSyncAfterCommit = false;
        _generation++;
        return wasActive && !string.Equals(textBoxText, viewModelQueryText, StringComparison.Ordinal);
    }

    public void Reset()
    {
        IsComposing = false;
        PendingSyncAfterCommit = false;
        _generation++;
    }

    public bool ShouldIgnoreKeyDown(Key key, string textBoxText)
    {
        if (key == Key.ImeProcessed)
        {
            return true;
        }

        if (!IsComposing)
        {
            return false;
        }

        if (key == Key.Escape || (string.IsNullOrEmpty(textBoxText) && !IsImeOrModifierKey(key)))
        {
            Reset();
            return false;
        }

        return true;
    }

    private static bool IsImeOrModifierKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.KanaMode or Key.HangulMode or
        Key.JunjaMode or Key.FinalMode or
        Key.HanjaMode or Key.KanjiMode or
        Key.ImeConvert or Key.ImeNonConvert or
        Key.ImeAccept or Key.ImeModeChange;
}
