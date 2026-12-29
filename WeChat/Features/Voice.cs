using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private InMemoryRandomAccessStream playing;
        private CancellationTokenSource voiceRequest;
        private ChatMessage playingMessage;
        private TextBlock playerStatus;
        private string endText;
        private readonly SemaphoreSlim recordGate = new SemaphoreSlim(1,1);
        private MediaCapture microphone;
        private InMemoryRandomAccessStream captureStream;
        private DispatcherTimer recordTimer;
        private bool recording;
        private bool voiceMode;

        private void StopPlayback()
        {
            voiceRequest?.Cancel();
            voiceRequest?.Dispose();
            voiceRequest = null;
            playingMessage = null;
            if (playing != null)
            {
                try { AudioPlayer.Stop(); AudioPlayer.Source = null; }
                catch (Exception) { }
                playing.Dispose();
                playing = null;
            }
            if (playerStatus != null) playerStatus.Text = endText ?? "";
            playerStatus = null;
            endText = "";
        }

        private void AudioEnded(object sender, RoutedEventArgs args) => StopPlayback();
        private void AudioFailed(object sender, ExceptionRoutedEventArgs args)
        {
            if (playing == null) return;
            var status = playerStatus;
            StopPlayback();
            if (status != null) status.Text = "设备无法播放语音，请检查音频输出。";
        }

        private async Task PlayWave(byte[] wave, TextBlock hint, string ended, CancellationToken token)
        {
            var stream = await PhotoTools.StreamOf(wave);
            if (token.IsCancellationRequested) { stream.Dispose(); return; }
            playing = stream;
            playerStatus = hint;
            endText = ended;
            hint.Text = "正在播放 · 再点一次停止";
            AudioPlayer.SetSource(stream, "audio/wav");
            AudioPlayer.Play();
        }

        private async void PlayVoice(ChatMessage item)
        {
            bool stop = playingMessage == item;
            StopPlayback();
            if (stop) { SendStatus.Text = ""; return; }
            voiceRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            playingMessage = item;
            var ct = voiceRequest.Token;
            SendStatus.Text = "正在读取语音…";
            featureBusy++;
            try
            {
                var data = await Task.Run(() => client.FetchAsync(item, item.Card.Primary, cdn, ct, null), ct);
                var wave = await Task.Run(() => VoiceCodec.Decode(data), ct);
                ct.ThrowIfCancellationRequested();
                Proto.Require(client.Mail.Available(item), "消息已撤回");
                await PlayWave(wave, SendStatus, "", ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    StopPlayback();
                    SendStatus.Text = "无法播放 · " + Error(ex);
                }
            }
            finally { featureBusy--; }
        }

        private async Task CancelRecording()
        {
            recordTimer?.Stop();
            await recordGate.WaitAsync();
            try { await DisposeRecorder(); }
            finally { recordGate.Release(); }
        }

        private async Task DisposeRecorder()
        {
            if (microphone != null)
            {
                if (recording)
                    try { await microphone.StopRecordAsync(); } catch (Exception) { }
                recording = false;
                microphone.Dispose();
                microphone = null;
            }
            captureStream?.Dispose();
            captureStream = null;
        }

        private async Task BeginRecording(CancellationToken token)
        {
            await recordGate.WaitAsync(token);
            try
            {
                await DisposeRecorder();
                microphone = new MediaCapture();
                await microphone.InitializeAsync(new MediaCaptureInitializationSettings
                    { StreamingCaptureMode = StreamingCaptureMode.Audio });
                token.ThrowIfCancellationRequested();
                Proto.Require(!suspended, "应用已挂起，请重新录制");
                var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Auto);
                profile.Audio = AudioEncodingProperties.CreatePcm(16000, 1, 16);
                captureStream = new InMemoryRandomAccessStream();
                await microphone.StartRecordToStreamAsync(profile, captureStream);
                recording = true;
                token.ThrowIfCancellationRequested();
                if (suspended) throw new OperationCanceledException();
            }
            catch { await DisposeRecorder(); throw; }
            finally { recordGate.Release(); }
        }

        private async Task<short[]> FinishRecording(CancellationToken token)
        {
            await recordGate.WaitAsync(token);
            try
            {
                Proto.Require(microphone != null && recording, "请重新录制");
                await microphone.StopRecordAsync();
                recording = false;
                return VoiceCodec.ReadRecording(await PhotoTools.Bytes(captureStream, 4 * 1024 * 1024));
            }
            finally { await DisposeRecorder(); recordGate.Release(); }
        }

        private void Voice_Click(object sender, RoutedEventArgs e)
        {
            if (sending || peer == null || Modal) return;
            StopPlayback();
            var panel = new StackPanel { Margin = new Thickness(20, 12, 20, 12), MaxWidth = 420 };
            var dest = peer;
            var token = ShowDetail("录制语音", new ScrollViewer { Content = panel });
            voiceMode = true;
            panel.Children.Add(LabelText("发给    " + Display(dest), 18));
            var reference = replyTo;
            if (reference != null) panel.Children.Add(LabelText("引用 · " + ShortLabel(reference.Preview), 14, true));
            var time = LabelText("00:00", 46);
            time.HorizontalAlignment = HorizontalAlignment.Center;
            time.Margin = new Thickness(0, 22, 0, 20);
            panel.Children.Add(time);
            var note = LabelText("最多 60 秒。录完后可以先试听。", 14, true);
            panel.Children.Add(note);
            var record = CommandButton("开始录音", () => { }, true);
            var listen = CommandButton("试听", () => { });
            var submit = CommandButton("发送语音", () => { }, true);
            listen.Visibility = submit.Visibility = Visibility.Collapsed;
            panel.Children.Add(record);
            panel.Children.Add(listen);
            panel.Children.Add(submit);
            var close = CommandButton("取消", () => { if (!sending) CloseDetail(); });
            panel.Children.Add(close);
            var tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            recordTimer = tick;
            var clock = new System.Diagnostics.Stopwatch();
            byte[] encoded = null;
            int duration = 0;
            Func<Task> finish = async () =>
            {
                if (token.IsCancellationRequested || !record.IsEnabled || !recording) return;
                tick.Stop();
                record.IsEnabled = false;
                record.Content = "重新录音";
                note.Text = "正在处理…";
                try
                {
                    var samples = await FinishRecording(token);
                    duration = samples.Length / 16;
                    encoded = await Task.Run(() => VoiceCodec.Encode(samples), token);
                    if (token.IsCancellationRequested) return;
                    time.Text = (duration / 1000.0).ToString("0.0") + "″";
                    note.Text = "已录好，可以试听或发送。";
                    listen.Visibility = submit.Visibility = Visibility.Visible;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { note.Text = Error(ex); }
                finally { record.IsEnabled = true; }
            };
            record.Click += async (s, args) =>
            {
                if (token.IsCancellationRequested || sending) return;
                if (recording) { await finish(); return; }
                StopPlayback();
                listen.Visibility = submit.Visibility = Visibility.Collapsed;
                record.IsEnabled = false;
                encoded = null;
                note.Text = "正在打开麦克风…";
                try
                {
                    await BeginRecording(token);
                    if (token.IsCancellationRequested) return;
                    clock.Restart();
                    time.Text = "00:00";
                    tick.Start();
                    note.Text = "正在录音，点停止后试听。";
                    record.Content = "停止录音";
                }
                catch (OperationCanceledException) { }
                catch (UnauthorizedAccessException) { note.Text = "请在系统隐私设置中允许使用麦克风。"; }
                catch (Exception ex) { note.Text = "麦克风不可用 · " + Error(ex); }
                finally { record.IsEnabled = true; }
            };
            tick.Tick += async (s, args) =>
            {
                if (token.IsCancellationRequested) { tick.Stop(); return; }
                time.Text = clock.Elapsed.ToString(@"mm\:ss");
                if (clock.ElapsedMilliseconds >= 60000) await finish();
            };
            listen.Click += async (s, args) =>
            {
                if (encoded == null || token.IsCancellationRequested) return;
                bool stop = playing != null;
                StopPlayback();
                if (stop) return;
                voiceRequest = CancellationTokenSource.CreateLinkedTokenSource(token);
                var ct = voiceRequest.Token;
                try
                {
                    var data = encoded;
                    var wav = await Task.Run(() => VoiceCodec.Decode(data), ct);
                    ct.ThrowIfCancellationRequested();
                    await PlayWave(wav, note, "试听结束", ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { note.Text = Error(ex); }
            };
            submit.Click += async (s, args) =>
            {
                if (sending || encoded == null || peer != dest || token.IsCancellationRequested) return;
                SetSending(true);
                StopPlayback();
                record.IsEnabled = listen.IsEnabled = submit.IsEnabled = close.IsEnabled = false;
                note.Text = "正在发送语音…";
                try
                {
                    var bytes = encoded;
                    await Task.Run(() => client.SendVoiceAsync(dest, bytes, duration, token, replyTo: reference), token);
                    MediaSent(reference);
                    CloseDetail();
                    SendStatus.Text = "";
                    await Sent();
                }
                catch (Exception ex) { note.Text = Error(ex) + "，请先核实是否发出。"; }
                finally { SetSending(false); close.IsEnabled = true; }
            };
            detailCleanup = () =>
            {
                tick.Stop();
                StopPlayback();
                voiceMode = false;
                encoded = null;
                _ = CancelRecording();
            };
        }
    }
}
