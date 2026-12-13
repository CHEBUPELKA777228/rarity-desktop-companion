using Microsoft.Playwright;
using System.Text.Json;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Rarity.Desktop.Services;

internal static class YouTubePlayer
{
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static IPlaywright? driver;
    private static IBrowser? browser;
    private static IPage? page;
    private static string? selectedId;
    internal static bool HasSession => page is { IsClosed: false } current && IdFromUrl(current.Url) is {} id && id == selectedId;

    internal static string? IdFromUrl(string url)
    {
        if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.UserInfo!="" || !uri.IsDefaultPort) return null;
        string? id = uri.Host.ToLowerInvariant() switch {
            "youtu.be" => uri.AbsolutePath.Trim('/'),
            "www.youtube.com" or "youtube.com" or "m.youtube.com" when uri.AbsolutePath=="/watch" => System.Web.HttpUtility.ParseQueryString(uri.Query)["v"],
            _ => null
        };
        return id!=null && Regex.IsMatch(id,"^[A-Za-z0-9_-]{11}$")?id:null;
    }

    private static async Task<IPage> PlayerPage()
    {
        if (page is {IsClosed:false} existing && (existing.Url=="about:blank" || IsYouTube(existing.Url))) return existing;
        driver ??= await Playwright.CreateAsync();
        if (browser?.IsConnected!=true)
            browser=await driver.Chromium.LaunchAsync(new(){Channel="msedge",Headless=false,ChromiumSandbox=true,
                IgnoreDefaultArgs=["--autoplay-policy=no-user-gesture-required","--mute-audio"]});
        page=await browser.NewPageAsync();
        page.SetDefaultTimeout(5000);
        return page;
    }

    private static bool IsYouTube(string url) => Uri.TryCreate(url,UriKind.Absolute,out var uri) && uri.Scheme=="https" && uri.Host=="www.youtube.com";

    private static bool SameSearch(string url,string query) => IsYouTube(url) && new Uri(url).AbsolutePath=="/results" &&
        System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["search_query"]==query;

    // Reading or starting media must not grant transient user activation.
    private static async Task<T> ReadPlayer<T>(ICDPSession session, string expression)
    {
        var response = await session.SendAsync("Runtime.evaluate", new()
        {
            ["expression"] = expression, ["returnByValue"] = true,
            ["awaitPromise"] = true, ["userGesture"] = false
        });
        if (response is not { } json || !json.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("value", out var value)) throw new InvalidOperationException("Player unavailable");
        return value.Deserialize<T>()!;
    }

    internal static async Task<string> ExecuteAsync(string command,string query,Func<string,string,bool> confirm,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(command=="youtube_play" && (query.Length is 0 or >500 || query.Any(char.IsControl)))return UiText.L("Denied: Specify a video title.", "Denied: укажи название ролика.");
        var direct=IdFromUrl(query);
        if(query.Contains("://") && direct==null)return UiText.L("Denied: Use a direct YouTube video link.", "Denied: нужна ссылка YouTube на конкретный ролик.");
        if(!await Gate.WaitAsync(0,token))return UiText.L("Denied: Another YouTube command is still running.", "Denied: предыдущая команда YouTube ещё выполняется.");
        ICDPSession? session = null;
        try {
            var next=command=="youtube_next";
            if(next&&!HasSession)return UiText.L("Denied: Start a video through Rarity first.", "Denied: сначала включи ролик через Рарити.");
            if(!confirm("YouTube",next?UiText.L("Play the next video?", "Перейти к следующему ролику?"):UiText.L("Open this video in Edge?\n", "Открыть ролик в Edge?\n")+query))return UiText.L("Denied: Canceled.", "Denied: отменено.");
            token.ThrowIfCancellationRequested();
            var tab=await PlayerPage();
            token.ThrowIfCancellationRequested();
            string? id=direct;
            if(next){
                var previous=IdFromUrl(tab.Url);
                if(previous==null || previous!=selectedId)return UiText.L("Denied: The tab changed.", "Denied: вкладка изменилась.");
                var nextLink=tab.Locator("a.ytp-next-button[href*='watch']").First;
                if(await nextLink.CountAsync()==0)
                    nextLink=tab.Locator("#related ytd-compact-video-renderer a[href*='/watch?'], #related yt-lockup-view-model a[href*='/watch?']").First;
                var href=await nextLink.GetAttributeAsync("href",new(){Timeout=5000});
                token.ThrowIfCancellationRequested();
                if(!IsYouTube(tab.Url)||IdFromUrl(tab.Url)!=previous)return UiText.L("Denied: The tab changed.", "Denied: вкладка изменилась.");
                id=IdFromUrl(new Uri(new Uri("https://www.youtube.com"),href??"/").AbsoluteUri);
                if(id==null||id==previous)return UiText.L("No next video is available.", "У плеера нет ссылки на следующий ролик.");
            } else if(id==null){
                var searchUrl="https://www.youtube.com/results?search_query="+Uri.EscapeDataString(query);
                await tab.GotoAsync(searchUrl,new(){WaitUntil=WaitUntilState.DOMContentLoaded,Timeout=18000});
                token.ThrowIfCancellationRequested();
                if(!SameSearch(tab.Url,query))return UiText.L("Check the browser to continue the search.", "Поиск требует внимания в окне браузера.");
                var href=await tab.Locator("ytd-video-renderer a#video-title[href*='/watch?']").First.GetAttributeAsync("href",new(){Timeout=12000});
                token.ThrowIfCancellationRequested();
                if(!SameSearch(tab.Url,query))return UiText.L("The tab changed. Selection stopped.", "Вкладка изменилась. Выбор остановлен.");
                id=IdFromUrl(new Uri(new Uri(searchUrl),href??"/").AbsoluteUri);
                if(id==null)return UiText.L("Search opened. Could not identify the first video.", "Поиск открыт. Не удалось определить первый ролик.");
            }
            token.ThrowIfCancellationRequested();
            await tab.GotoAsync("https://www.youtube.com/watch?v="+id,new(){WaitUntil=WaitUntilState.DOMContentLoaded,Timeout=18000});
            selectedId=id;
            session = await tab.Context.NewCDPSessionAsync(tab);
            double? previousTime=null;
            string status=UiText.L("player loading", "плеер загружается");
            bool requestedPlayback = false;
            var deadline=Stopwatch.StartNew();
            while(deadline.Elapsed.TotalSeconds<10){
                await Task.Delay(400,token);
                if(IdFromUrl(tab.Url)!=id)return UiText.L("The tab changed. Verification stopped.", "Вкладка изменилась. Проверка остановлена.");
                var state = await ReadPlayer<double[]>(session, """
                    (() => {
                        if (document.querySelector('.ad-showing')) return [-1];
                        const video = document.querySelector('video.html5-main-video');
                        if (!video) return [];
                        return [video.currentTime, video.paused ? 1 : 0, video.muted ? 0 : video.volume,
                                video.ended ? 1 : 0, video.readyState];
                    })()
                    """);
                token.ThrowIfCancellationRequested();
                if (state is [-1])
                {
                    previousTime = null;
                    status = UiText.L("ad playing, video playback unconfirmed", "идёт реклама, воспроизведение самого ролика пока не подтверждено");
                    continue;
                }
                if(state.Length!=5)continue;
                status=UiText.L($"position {state[0]:F2} s, player volume {state[2]:P0}", $"позиция {state[0]:F2} с, громкость плеера {state[2]:P0}");
                if(state[1]==0 && state[3]==0 && state[4]>=2 && previousTime is {} t && state[0]>t+.1 && state[0]-t<3)
                    return UiText.L($"YouTube {id} is playing. {t:F2} → {state[0]:F2} s, player volume {state[2]:P0}.", $"YouTube {id} играет. {t:F2} → {state[0]:F2} с, громкость плеера {state[2]:P0}.");
                if (state[1] == 0 && state[0] > 0) requestedPlayback = true;
                previousTime=state[1]==0?state[0]:null;
                if (state[1] == 1)
                {
                    status = UiText.L("paused, ", "пауза, ") + status;
                    if (!requestedPlayback && state[4] >= 2 && state[3] == 0 && state[0] < 0.5)
                    {
                        requestedPlayback = true;
                        // Use the ordinary media API so Edge keeps control of its autoplay policy.
                        var outcome = await ReadPlayer<string>(session, $$"""
                            (async () => {
                                if (new URL(location.href).searchParams.get('v') !== '{{id}}' ||
                                    document.querySelector('.ad-showing')) return 'changed';
                                const v = document.querySelector('video.html5-main-video');
                                if (!v) return 'loading';
                                return Promise.race([
                                    v.play().then(() => 'requested', e => e.name),
                                    new Promise(resolve => setTimeout(() => resolve('pending'), 800))
                                ]);
                            })()
                            """);
                        if (outcome == "NotAllowedError")
                            return UiText.L($"Video {id} opened. {status}. Click Play once in Edge.", $"Ролик {id} открыт. {status}. Edge требует нажатия: нажми ▶ один раз.");
                    }
                }
            }
            return UiText.L($"Video {id} opened. {status}. If you see Play, click it once.", $"Ролик {id} открыт. {status}. Если видна кнопка ▶, нажми её один раз.");
        } catch(PlaywrightException) { return UiText.L($"Could not verify playback. Check Edge and click Play if needed.", $"Действие YouTube не подтверждено. Проверь окно Edge. Если видна кнопка ▶, нажми её один раз."); }
        catch(TimeoutException) { return UiText.L("YouTube timed out. Check the open tab.", "YouTube не успел загрузить плеер. Проверь открытую страницу."); }
        catch (InvalidOperationException) { return UiText.L("Could not verify playback.", "Не удалось проверить состояние плеера."); }
        finally
        {
            try { if (session is not null) await session.DetachAsync(); }
            catch (PlaywrightException) { /* The user closed the page. */ }
            finally { Gate.Release(); }
        }
    }
}
