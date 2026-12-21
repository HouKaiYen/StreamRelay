using System.Windows;
using System.Windows.Controls;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;

namespace StreamRelay;

internal sealed class PreviewWindow : Window
{
    private readonly VideoView _video = new();
    private readonly TextBlock _status = new() { Text = "正在連線…", Margin = new Thickness(8) };
    private LibVLC? _engine;
    private MediaPlayer? _player;
    private bool _closed;

    public Uri Address { get; }

    public PreviewWindow(Uri address)
    {
        Address = address;
        Title = $"攝影機來源預覽 — {address.Host}";
        Width = 800;
        Height = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        DockPanel panel = new();
        DockPanel.SetDock(_status, Dock.Bottom);
        panel.Children.Add(_status);
        panel.Children.Add(_video);
        Content = panel;
        ContentRendered += StartPlayback;
    }

    private void StartPlayback(object? sender, EventArgs e)
    {
        ContentRendered -= StartPlayback;
        try
        {
            Core.Initialize();
            _engine = new LibVLC();
            _player = new MediaPlayer(_engine);
            _video.MediaPlayer = _player;
            _player.Playing += (_, _) => SetStatus("播放中");
            _player.EncounteredError += (_, _) => SetStatus("無法播放，請確認攝影機連線、網址及帳密。");
            _player.EndReached += (_, _) => SetStatus("串流已結束。");
            using Media media = new(_engine, Address);
            media.AddOption(":rtsp-tcp");
            if (!_player.Play(media))
                SetStatus("無法啟動來源預覽。");
        }
        catch (Exception)
        {
            SetStatus("播放器初始化失敗，請確認安裝資料夾包含完整播放元件。");
        }
    }

    private void SetStatus(string message) => Dispatcher.InvokeAsync(() =>
    {
        if (!_closed)
            _status.Text = message;
    });

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _video.MediaPlayer = null;
        _player?.Stop();
        _player?.Dispose();
        _engine?.Dispose();
        base.OnClosed(e);
    }
}
