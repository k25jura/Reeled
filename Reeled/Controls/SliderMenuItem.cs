using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Reeled.Controls;

/// <summary>
/// A slider that sits in a menu as one of its rows. Up/Down move through the menu as usual, Left/Right
/// change the value, and screen readers get a slider. Using it never closes the menu.
/// The template is SliderMenuItemStyle in App.xaml.
/// </summary>
public sealed class SliderMenuItem : MenuFlyoutItem
{
    private Slider? _slider;
    private double _value;

    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;
    /// <summary>How far one Left/Right press goes.</summary>
    public double KeyStep { get; set; } = 1;

    /// <summary>Raised when the user moves the slider, not when <see cref="Value"/> is set from code.</summary>
    public event EventHandler<double>? ValueChangedByUser;

    public double Value
    {
        get => _value;
        set
        {
            double old = _value;
            _value = Math.Clamp(value, Minimum, Maximum);
            if (_slider != null) _slider.Value = _value;
            if (old != _value && FrameworkElementAutomationPeer.FromElement(this) is Peer peer)
            {
                peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, old, _value);
            }
        }
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_slider != null) _slider.ValueChanged -= OnSliderValueChanged;
        _slider = GetTemplateChild("PART_Slider") as Slider;
        if (_slider == null) return;
        _slider.Minimum = Minimum;
        _slider.Maximum = Maximum;
        _slider.StepFrequency = Step;
        _slider.Value = _value;
        _slider.ValueChanged += OnSliderValueChanged;
    }

    private void OnSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e) => SetByUser(e.NewValue);

    private void SetByUser(double value)
    {
        double old = _value;
        Value = value;
        if (old != _value) ValueChangedByUser?.Invoke(this, _value);
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left: SetByUser(_value - KeyStep); break;
            case VirtualKey.Right: SetByUser(_value + KeyStep); break;
            case VirtualKey.Home: SetByUser(Minimum); break;
            case VirtualKey.End: SetByUser(Maximum); break;
            // Would "click" the row and close the menu
            case VirtualKey.Enter or VirtualKey.Space: break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space) e.Handled = true;
        else base.OnKeyUp(e);
    }

    // A press on the label or the padding isn't a command either
    protected override void OnPointerPressed(PointerRoutedEventArgs e) => e.Handled = true;
    protected override void OnPointerReleased(PointerRoutedEventArgs e) => e.Handled = true;
    protected override void OnTapped(TappedRoutedEventArgs e) => e.Handled = true;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(SliderMenuItem owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(SliderMenuItem);
        protected override string GetNameCore() => base.GetNameCore() is { Length: > 0 } name ? name : owner.Text;
        // The slider inside is the same thing twice
        protected override System.Collections.Generic.IList<AutomationPeer> GetChildrenCore() => new System.Collections.Generic.List<AutomationPeer>();
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);

        public bool IsReadOnly => false;
        public double Minimum => owner.Minimum;
        public double Maximum => owner.Maximum;
        public double Value => owner.Value;
        public double SmallChange => owner.KeyStep;
        public double LargeChange => owner.KeyStep;
        public void SetValue(double value) => owner.SetByUser(value);
    }
}
