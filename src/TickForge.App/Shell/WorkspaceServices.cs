using Avalonia.Controls;
using Avalonia.Input;

namespace TickForge.App.Shell;

public enum LinkGroup
{
    None,
    Blue,
    Green,
    Red
}

/// <summary>
/// Quantower PresentationLayer LinkingManager parity: synchronizes symbol changes across linked panels.
/// </summary>
public sealed class LinkingManager
{
    public LinkGroup ActiveGroup { get; set; } = LinkGroup.Blue;
    public event Action<int>? SymbolChanged;

    public void BroadcastSymbol(int symbolId) => SymbolChanged?.Invoke(symbolId);
}

/// <summary>
/// Quantower PresentationLayer HotkeysManager parity that never hijacks unmodified typing inside text inputs.
/// </summary>
public sealed class HotkeysManager
{
    private readonly Dictionary<(Key Key, KeyModifiers Mods), Action> _bindings = new();

    public void Register(Key key, KeyModifiers modifiers, Action handler) =>
        _bindings[(key, modifiers)] = handler;

    public bool TryDispatch(KeyEventArgs e, TopLevel? topLevel)
    {
        if (e.KeyModifiers == KeyModifiers.None)
        {
            var focused = topLevel?.FocusManager?.GetFocusedElement();
            if (focused is TextBox or NumericUpDown)
                return false;
        }

        if (_bindings.TryGetValue((e.Key, e.KeyModifiers), out var action))
        {
            action();
            e.Handled = true;
            return true;
        }
        return false;
    }
}
