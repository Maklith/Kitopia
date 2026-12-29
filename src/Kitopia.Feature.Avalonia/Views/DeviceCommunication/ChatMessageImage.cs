using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Localization;

namespace Kitopia.Feature.Avalonia.DeviceCommunication.Views;

public sealed class ChatMessageImage : Image
{
    public static readonly StyledProperty<string?> ErrorTextProperty =
        AvaloniaProperty.Register<ChatMessageImage, string?>(nameof(ErrorText));

    public bool FullResolution { get; set; }

    private Visual[] _ancestors = [];

    public string? ErrorText
    {
        get => GetValue(ErrorTextProperty);
        private set => SetValue(ErrorTextProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindMessage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnbindMessage();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UnbindMessage();
        if (this.IsAttachedToVisualTree()) BindMessage();
    }

    private void BindMessage()
    {
        if (DataContext is not DeviceChatMessageItem { HasImage: true } || _ancestors.Length != 0) return;

        // A virtualized container can remain attached while hidden, as can the other bubble direction.
        _ancestors = this.GetSelfAndVisualAncestors().ToArray();
        foreach (var visual in _ancestors) visual.PropertyChanged += OnVisibilityChanged;
        UpdateImage();
    }

    private void UnbindMessage()
    {
        foreach (var visual in _ancestors) visual.PropertyChanged -= OnVisibilityChanged;
        _ancestors = [];
        ClearImage();
        ErrorText = null;
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) UpdateImage();
    }

    private void UpdateImage()
    {
        if (_ancestors.Length == 0 || _ancestors.Any(visual => !visual.IsVisible))
        {
            ClearImage();
            return;
        }
        if (Source is not null || ErrorText is not null ||
            DataContext is not DeviceChatMessageItem { ImageBytes: { Length: > 0 } bytes }) return;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            Source = FullResolution ? new Bitmap(stream) : DecodeThumbnail(stream, bytes);
        }
        catch (Exception)
        {
            ErrorText = Lang.Format("lang.kitopia.image_value", FileChatMessageItem.FormatFileSizeLabel(bytes.LongLength));
        }
    }

    private void ClearImage()
    {
        if (Source is not Bitmap bitmap) return;
        Source = null;
        bitmap.Dispose();
    }

    private Bitmap DecodeThumbnail(Stream stream, byte[] bytes)
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var pixels = (int)Math.Ceiling(320 * Math.Clamp(scale, 1, 2));
        // Chat senders encode PNG. Read IHDR to constrain the longer edge without decoding a full bitmap.
        if (bytes.Length >= 24 && BinaryPrimitives.ReadUInt64BigEndian(bytes) == 0x89504E470D0A1A0A &&
            bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20));
            if (width <= 0 || height <= 0) throw new InvalidDataException();
            return width >= height
                ? Bitmap.DecodeToWidth(stream, Math.Min(width, pixels))
                : Bitmap.DecodeToHeight(stream, Math.Min(height, pixels));
        }

        // Preserve other formats supported by the platform decoder.
        var image = new Bitmap(stream);
        var size = image.PixelSize;
        var longest = Math.Max(size.Width, size.Height);
        if (longest <= pixels) return image;
        using (image)
        {
            var factor = (double)pixels / longest;
            return image.CreateScaledBitmap(new PixelSize(Math.Max(1, (int)Math.Round(size.Width * factor)),
                Math.Max(1, (int)Math.Round(size.Height * factor))));
        }
    }
}
