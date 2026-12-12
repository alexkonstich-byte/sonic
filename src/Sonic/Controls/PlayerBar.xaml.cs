using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sonic.Core.Models;
using Sonic.ViewModels;

namespace Sonic.Controls;

/// <summary>Now-playing bar shown above the status bar while something is queued.</summary>
public sealed partial class PlayerBar : UserControl
{
    private bool _dragging;

    public PlayerBar()
    {
        Player = App.GetService<PlayerViewModel>();
        InitializeComponent();

        // The slider marks pointer events handled, so listen with handledEventsToo.
        SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnSeekPointerPressed), true);
        SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnSeekPointerReleased), true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnSeekPointerReleased), true);
    }

    public PlayerViewModel Player { get; }

    private void OnSeekPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Stop the 250 ms position timer from moving the thumb while it is being dragged.
        _dragging = true;
        Player.IsSeeking = true;
    }

    private void OnSeekPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Player.IsSeeking = false;
        Player.Seek(SeekSlider.Value); // seek once, on release
    }

    private void OnSeekValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_dragging || Player.IsUpdatingPosition) return;
        // Changes coming from the timer match the player's position; anything else is the keyboard (arrows, Home/End).
        if (Math.Abs(e.NewValue - Player.Position) > 0.5) Player.Seek(e.NewValue);
    }

    public Brush RepeatBrush(bool on) =>
        (Brush)Application.Current.Resources[on ? "AccentTextFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"];

    private void OnQueueItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Track track) Player.PlayQueueItemCommand.Execute(track);
    }
}
