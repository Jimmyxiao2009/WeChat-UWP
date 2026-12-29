using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;

namespace WeChat
{
    public sealed partial class MainPage
    {

        private StickerArchive openArchive;
        private async void OpenPack(StickerView view, StickerPack summary, int number = 0, bool refresh = false)
        {
            if (lifetime.IsCancellationRequested || settingBusy || sending) return;
            var pane = new StickerPane();
            var ct = pane.Token = ShowDetail(summary.Name, pane.Root, () => ShowStickerTab(view),
                "刷新", () => OpenPack(view, summary, 0, true));
            detailCleanup = pane.StopImages;
            var index = stickerIndex;
            pane.Status.Text = "正在读取表情包…";
            featureBusy++;
            try
            {
                var pack = index.LastDetail;
                string warning = null;
                if (refresh || pack?.Id != summary.Id)
                {
                    pack = await Task.Run(() => client.StickerPackAsync(summary.Id, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    try { await Task.Run(() => client.StickerCaptionsAsync(pack, ct), ct); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    { warning = "说明暂时不可用 · " + Error(ex); }
                    ct.ThrowIfCancellationRequested();
                    if (openArchive?.Product != pack.Id || refresh) openArchive = null;
                    index.LastDetail = pack;
                }
                if (index.Added == null) await StickerSync(false);
                ct.ThrowIfCancellationRequested();
                bool added = index.Added?.Contains(pack.Id) == true;
                if (!string.IsNullOrWhiteSpace(pack.Description))
                {
                    var intro = LabelText(pack.Description, 14, true);
                    intro.Margin = new Thickness(12,9,12,6);
                    intro.MaxLines = 2;
                    intro.TextTrimming = TextTrimming.CharacterEllipsis;
                    pane.Header.Children.Add(intro);
                }
                bool ready = openArchive?.Product == pack.Id;
                if (pack.Free && index.Added != null)
                {
                    var bar = Columns(added ? 2 : 1);
                    var membership = StickerButton(added ? "移除合集" : "添加到我的合集", () =>
                        EditPack(view, pack, pane, !added), !added);
                    membership.IsEnabled = added || pack.Items.Count > 0;
                    bar.Children.Add(membership);
                    if (added)
                    {
                        var download = StickerButton(ready ? "本次已下载" : "下载整套", () => GetPack(view, pane, pack, number));
                        download.IsEnabled = !ready && pack.Items.Count > 0;
                        Grid.SetColumn(download, 1);
                        bar.Children.Add(download);
                    }
                    pane.Header.Children.Add(bar);
                }
                if (pack.Items.Count == 0) { pane.Status.Text = "这套表情暂无可用内容"; return; }
                number = Math.Min(number, (pack.Items.Count - 1) / SavedPageSize);
                FillStickerGrid(view, pane, pack.Items.Skip(number * SavedPageSize).Take(SavedPageSize).ToList(), pack, false, number);
                StickerPager(pane, number, pack.Items.Count, SavedPageSize, false, page => OpenPack(view, pack, page));
                pane.Status.Text = warning ?? (index.Added == null ? "合集未同步，请返回后重试" :
                    !pack.Free ? "仅供浏览，暂不支持此类表情包" :
                    added ? "共 " + pack.Items.Count + " 个表情 · 轻触预览并发送" : "免费 · 添加到合集后可发送");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!ct.IsCancellationRequested) pane.Status.Text = Error(ex); }
            finally { featureBusy--; }
        }

        private async void GetPack(StickerView view, StickerPane pane, StickerPack pack, int number)
        {
            var ct = pane.Token;
            if (ct.IsCancellationRequested || settingBusy || sending) return;
            featureBusy++;
            var panel = new StackPanel { Margin = new Thickness(16) };
            var status = LabelText("正在获取表情包…", 16);
            panel.Children.Add(status);
            panel.Children.Add(CommandButton("取消下载", () => CloseDetail(true)));
            var token = ShowDetail(pack.Name, panel, () => OpenPack(view, pack, number));
            var progress = new Progress<int>(n =>
            {
                if (!token.IsCancellationRequested) status.Text = n == 100 ? "正在校验整套表情…" : "正在下载整套表情 " + n + "%";
            });
            try
            {
                var file = await Task.Run(() => client.DownloadPackAsync(pack, cdn, token, progress), token);
                token.ThrowIfCancellationRequested();
                openArchive = file;
                OpenPack(view, pack, number);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                status.Text = "下载未完成 · " + Error(ex);
                ((Button)panel.Children[1]).Content = "返回合集";
            }
            finally { featureBusy--; }
        }

        private async void EditPack(StickerView view, StickerPack pack, StickerPane pane, bool add)
        {
            var ct = pane.Token;
            if (ct.IsCancellationRequested || settingBusy || sending) return;
            string verb = add ? "添加" : "移除";
            if (!await Confirm(verb + "表情包", (add ? "把免费表情包“" : "将“") + pack.Name +
                (add ? "”添加到微信账号的合集？" : "”从微信账号的合集中移除？其他设备也会同步。"), verb) ||
                ct.IsCancellationRequested || settingBusy || sending) return;
            await ChangeStickers(pane.Status, ct, async () =>
            {
                var list = await Task.Run(() => client.ChangePackAsync(pack.Id, add, ct), ct);
                ct.ThrowIfCancellationRequested();
                stickerIndex.Replace(list);
                addedError = null;
                if (!add) openArchive = null;
            }, () => OpenPack(view, pack));
        }

        private async Task<OnlineSticker> WithMetadata(OnlineSticker item, CancellationToken ct)
        {
            if (item.Source != null) return item;
            var result = await Task.Run(() => client.StickerMetadataAsync(new[] { item.Id }, ct), ct);
            ct.ThrowIfCancellationRequested();
            OnlineSticker found;
            Proto.Require(result.TryGetValue(item.Id, out found), "此表情暂时无法读取");
            var saved = stickerIndex.Saved;
            if (saved != null && saved.Ids.Contains(item.Id)) saved.Metadata[item.Id] = found;
            return found;
        }

        private async void SelectSticker(StickerView view, StickerPane pane, OnlineSticker item, StickerPack pack, int number)
        {
            var ct = pane.Token;
            if (ct.IsCancellationRequested || sending || settingBusy) return;
            if (pack != null && (!pack.Free || stickerIndex.Added?.Contains(pack.Id) != true))
            {
                pane.Status.Text = pack.Free ? "请先将这套表情添加到合集" : "暂不支持发送这套表情";
                return;
            }
            if (pack != null && openArchive?.Product != pack.Id && !item.HasOriginal)
            {
                pane.Status.Text = "这套表情需要先点“下载整套”";
                return;
            }
            pane.Status.Text = "正在读取原表情…";
            pane.Root.IsHitTestVisible = false;
            featureBusy++;
            try
            {
                var current = await WithMetadata(item, ct);
                var file = pack == null || openArchive?.Product != pack.Id ? null : openArchive;
                byte[] data = file == null ? await media.Emoji(current.Source, ct) :
                    await Task.Run(() => file.Get(item.Id, true), ct);
                ct.ThrowIfCancellationRequested();
                Proto.Require(CdnChannel.Digest(data) == item.Id, "此表情只有替代格式，无法核对原图");
                byte[] poster;
                if (StickerArchive.IsWxgf(data))
                {
                    if (file != null) poster = await Task.Run(() => file.Get(item.Id, false), ct);
                    else if (!stickerIndex.Stills.TryGetValue(item.Id, out poster))
                        poster = await media.StickerThumbnail(current.Thumbnail, ct);
                    poster = await Task.Run(() => PhotoTools.StickerStill(poster), ct);
                }
                else poster = await Task.Run(() => PhotoTools.StickerPoster(data), ct);
                ct.ThrowIfCancellationRequested();
                await ConfirmAttachment(item.Caption ?? pack?.Name ?? "我的表情", data, null, poster,
                    () => { if (pack == null) ShowStickerTab(view); else OpenPack(view, pack, number); }, true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    pane.Status.Text = Error(ex) + (pack != null && openArchive == null ? "，可试试下载整套" : "，请同步后重试");
                    if (pack == null) stickerIndex.Saved?.Metadata.Remove(item.Id);
                }
            }
            finally { pane.Root.IsHitTestVisible = true; featureBusy--; }
        }
    }
}
