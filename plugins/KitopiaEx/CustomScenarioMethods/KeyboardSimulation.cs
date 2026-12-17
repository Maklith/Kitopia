using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using PluginCore.Localization;
using PluginCore.CustomScenario.Attribute.Scenario;
using SharpHook;
using SharpHook.Data;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.keyboard")]
public class KeyboardSimulation(IEventSimulator? simulator = null)
{
    private readonly IEventSimulator _simulator = simulator ?? new EventSimulator();

    [ScenarioMethod("lang.kitopiaex.chord", "gesture=lang.kitopiaex.gesture", "ct=lang.kitopiaex.utility.cancellation", Id = "keyboard.chord")]
    public void Chord([SelfInput] string gesture = "Ctrl+Shift+S", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var chord = KeyGesture.Parse(gesture);
        var key = chord.Key switch
        {
            >= Key.D0 and <= Key.D9 => chord.Key.ToString()[1..],
            Key.Return => "Enter", Key.Back => "Backspace", Key.Capital => "CapsLock",
            Key.Snapshot => "PrintScreen", Key.Scroll => "ScrollLock", Key.Apps => "ContextMenu",
            Key.Prior => "PageUp", Key.Next => "PageDown", Key.OemPlus => "Equals",
            Key.OemMinus => "Minus", Key.OemPeriod => "Period", Key.OemComma => "Comma",
            Key.Oem1 => "Semicolon", Key.Oem2 => "Slash", Key.Oem3 => "BackQuote",
            Key.Oem4 => "OpenBracket", Key.Oem5 => "Backslash", Key.Oem6 => "CloseBracket", Key.Oem7 => "Quote",
            Key.Divide or Key.Multiply or Key.Subtract or Key.Add or Key.Decimal or Key.Separator => "NumPad" + chord.Key,
            _ => chord.Key.ToString()
        };
        if (!Enum.TryParse<KeyCode>("Vc" + key, out var code) || !Enum.IsDefined(chord.Key) ||
            chord.Key is Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt)
            throw new ArgumentException(nameof(gesture));
        var keys = new List<KeyCode>(5);
        if (chord.KeyModifiers.HasFlag(KeyModifiers.Control)) keys.Add(KeyCode.VcLeftControl);
        if (chord.KeyModifiers.HasFlag(KeyModifiers.Alt)) keys.Add(KeyCode.VcLeftAlt);
        if (chord.KeyModifiers.HasFlag(KeyModifiers.Shift)) keys.Add(KeyCode.VcLeftShift);
        if (chord.KeyModifiers.HasFlag(KeyModifiers.Meta)) keys.Add(KeyCode.VcLeftMeta);
        keys.Add(code);
        var result = _simulator.SimulateKeyStroke(keys);
        if (result != UioHookResult.Success) throw new InvalidOperationException(Lang.Format("lang.kitopiaex.chord_failed", result));
    }

    [ScenarioMethod("lang.kitopiaex.press_keyboard_key", "key=lang.kitopiaex.key", Id = "按下键盘按键")]
    public void PressKey([SelfInput] KeyCode key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _simulator.SimulateKeyPress(key);
    }

    [ScenarioMethod("lang.kitopiaex.release_keyboard_key", "key=lang.kitopiaex.key", Id = "释放键盘按键")]
    public void ReleaseKey([SelfInput] KeyCode key, CancellationToken ct)
    {
        _simulator.SimulateKeyRelease(key);
    }

    [ScenarioMethod("lang.kitopiaex.press_keyboard_key_and_release_after_delay", "key=lang.kitopiaex.key", Id = "按下键盘按键并延迟释放")]
    public async Task PressAndReleaseKey([SelfInput] KeyCode key, CancellationToken ct)
    {
        PressKey(key, ct);
        try
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseKey(key, CancellationToken.None);
        }
    }
}
