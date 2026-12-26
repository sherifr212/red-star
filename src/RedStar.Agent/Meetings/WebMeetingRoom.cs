using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Microsoft.Playwright;

namespace RedStar.Agent.Meetings;

/// <summary>
/// A meeting attended through the meeting app's own web page as an openly named guest, in a visible window of the installed
/// Edge or Chrome, in a fresh profile without the owner's sign-ins. What differs between apps (the controls, the
/// words on the page, its structure) is in the subclasses.
/// </summary>
/// <remarks>
/// <para><b>What it may touch.</b> Every click goes through <see cref="ClickFirstAsync"/> with one of a subclass's
/// <c>static</c> selector lists, and the only thing ever typed is the guest name. None of them is a compose box, reaction,
/// raise hand, share or "end meeting" control. Microphone and camera are refused in the page itself, so nothing can be sent
/// even if a toggle is misread.</para>
/// <para><b>No disguise.</b> Meeting apps detect automated guests and hold or block them. That decision is theirs and the
/// organizer's: nothing here hides, retries a refusal, signs in or solves a CAPTCHA.</para>
/// </remarks>
internal abstract class WebMeetingRoom(string browserChannel, bool headless, Func<IBrowserContext, Task>? prepare) : IMeetingRoom
{
    /// <summary>Makes the microphone, the camera and screen sharing unavailable to the page, before any of its code runs.</summary>
    private const string RefuseDevices = """
        (() => {
          const refuse = () => Promise.reject(new DOMException('This guest only listens.', 'NotAllowedError'));
          if (window.MediaDevices) {
            MediaDevices.prototype.getUserMedia = refuse;
            MediaDevices.prototype.getDisplayMedia = refuse;
          }
          for (const name of ['getUserMedia', 'webkitGetUserMedia']) {
            if (name in Navigator.prototype) Navigator.prototype[name] = (_c, _ok, fail) => fail && fail(new DOMException('This guest only listens.', 'NotAllowedError'));
          }
        })();
        """;

    /// <summary>
    /// Reads the page and changes nothing in it. The page's text is returned only while no captions are shown, so spoken
    /// words never look like a page message.
    /// </summary>
    private const string Read = """
        () => {
          const visible = selector => [...document.querySelectorAll(selector)].some(e => e.checkVisibility());
          const { inCall, panel, captions } = (PAGE_PARTS)(visible);
          let screen = null;
          const shared = SHARED_SCREEN;
          if (shared) {
            const canvas = document.createElement('canvas');
            [canvas.width, canvas.height] = [48, 27];
            const draw = canvas.getContext('2d', { willReadFrequently: true });
            try {
              draw.drawImage(shared, 0, 0, 48, 27);
              const px = draw.getImageData(0, 0, 48, 27).data;
              screen = Array.from({ length: 48 * 27 }, (_, i) => Math.round((px[4 * i] + px[4 * i + 1] + px[4 * i + 2]) / 3));
            } catch { /* a protected video: nothing to read */ }
          }
          return JSON.stringify({ inCall, screen, captionsShown: panel || captions.length > 0, captions, text: panel ? '' : (document.body?.innerText ?? '').slice(0, 20000) });
        }
        """;

    private const string Picture = """
        () => {
          const shared = SHARED_SCREEN;
          if (!shared) return null;
          const scale = Math.min(1, 1920 / Math.max(shared.videoWidth, shared.videoHeight));
          const canvas = document.createElement('canvas');
          canvas.width = Math.round(shared.videoWidth * scale);
          canvas.height = Math.round(shared.videoHeight * scale);
          canvas.getContext('2d').drawImage(shared, 0, 0, canvas.width, canvas.height);
          return canvas.toDataURL('image/jpeg', 0.85).split(',')[1];
        }
        """;

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private bool _entered;
    private DateTimeOffset? _callGoneSince;

    protected IPage Page => _page!;

    /// <summary>The app's name, for messages to the owner.</summary>
    protected abstract string AppName { get; }

    protected abstract string GuestNameInput { get; }

    /// <summary>What may be clicked on the way to the guest name field.</summary>
    protected abstract IReadOnlyList<string[]> BeforeName { get; }

    protected abstract string[] CameraOff { get; }

    protected abstract string[] MicrophoneOff { get; }

    protected abstract string[] JoinNow { get; }

    protected abstract string[] Leave { get; }

    /// <summary>"Leave" in the menu that <see cref="Leave"/> may open; empty when it leaves at once.</summary>
    protected virtual string[] LeaveOnly => [];

    /// <summary>JavaScript: a function of <c>visible(selector)</c> that returns <c>{ inCall, panel, captions: [{ speaker, text }] }</c>.</summary>
    protected abstract string PageParts { get; }

    /// <summary>JavaScript expression: the video of a screen someone shares, or undefined. It must never match a camera.</summary>
    protected abstract string SharedScreenVideo { get; }

    protected abstract Regex LobbyText { get; }

    protected abstract Regex DeniedText { get; }

    protected abstract Regex EndedText { get; }

    protected abstract Regex NeedsOwnerText { get; }

    public async Task JoinAsync(Uri meeting, string guestName, CancellationToken cancellationToken)
    {
        _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Channel = browserChannel,
            Headless = headless,
            Args = ["--deny-permission-prompts"],
        }).ConfigureAwait(false);

        // English, so the few controls found by their label have a known one.
        var context = await _browser.NewContextAsync(new BrowserNewContextOptions { Locale = "en-US", AcceptDownloads = false }).ConfigureAwait(false);
        await context.AddInitScriptAsync(RefuseDevices).ConfigureAwait(false);
        if (prepare is not null)
        {
            await prepare(context).ConfigureAwait(false);
        }

        _page = await context.NewPageAsync().ConfigureAwait(false);
        await _page.GotoAsync(meeting.AbsoluteUri, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 }).ConfigureAwait(false);

        var name = _page.Locator(GuestNameInput).First;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((await ReadAsync(cancellationToken).ConfigureAwait(false)).State is RoomState.SignInRequired or RoomState.Denied or RoomState.Ended)
            {
                return; // the session's own reading reports it
            }

            // Only after the check above: a page elsewhere may have a field of the same name, and gets nothing typed.
            if (await name.IsVisibleAsync().ConfigureAwait(false))
            {
                break;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new InvalidOperationException($"The {AppName} page did not offer to join as a guest. The meeting may not allow guests, or the page has changed.");
            }

            foreach (var control in BeforeName)
            {
                await ClickFirstAsync(control).ConfigureAwait(false);
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        await name.FillAsync(guestName).ConfigureAwait(false);
        await ClickFirstAsync(CameraOff).ConfigureAwait(false);
        await ClickFirstAsync(MicrophoneOff).ConfigureAwait(false);
        for (var attempt = 0; !await ClickFirstAsync(JoinNow).ConfigureAwait(false); attempt++)
        {
            if (attempt == 40)
            {
                throw new InvalidOperationException($"The {AppName} page has no usable join button; the page may have changed.");
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<RoomReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (_page is null || _page.IsClosed)
        {
            return new RoomReading(RoomState.Ended, false, []);
        }

        if (Uri.TryCreate(_page.Url, UriKind.Absolute, out var url) && url.Scheme is not ("about" or "chrome-error") && !IsAppHost(url.Host))
        {
            return new RoomReading(_entered ? RoomState.Ended : StateElsewhere(url), false, []);
        }

        PageReading page;
        try
        {
            var script = Read.Replace("PAGE_PARTS", PageParts, StringComparison.Ordinal).Replace("SHARED_SCREEN", SharedScreenVideo, StringComparison.Ordinal);
            page = JsonSerializer.Deserialize(await _page.EvaluateAsync<string>(script).ConfigureAwait(false), RoomJson.Default.PageReading)!;
        }
        catch (PlaywrightException) when (_page.IsClosed || _browser?.IsConnected != true)
        {
            return new RoomReading(RoomState.Ended, false, []); // the owner closed the window
        }
        catch (PlaywrightException)
        {
            return new RoomReading(_entered ? RoomState.InMeeting : RoomState.Joining, false, []); // mid-navigation; read again
        }

        return new RoomReading(State(page), page.CaptionsShown, page.Captions, page.Screen);
    }

    public abstract Task ShowCaptionsAsync(CancellationToken cancellationToken);

    public async Task<byte[]?> CaptureSharedScreenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var script = Picture.Replace("SHARED_SCREEN", SharedScreenVideo, StringComparison.Ordinal);
            return _page is { IsClosed: false } && await _page.EvaluateAsync<string?>(script).ConfigureAwait(false) is { Length: > 0 } picture
                ? Convert.FromBase64String(picture)
                : null;
        }
        catch (PlaywrightException)
        {
            return null; // sharing stopped, or the video is protected
        }
    }

    public async Task LeaveAsync()
    {
        if (_page is null || _page.IsClosed)
        {
            return;
        }

        try
        {
            if (await ClickFirstAsync(Leave).ConfigureAwait(false))
            {
                await Task.Delay(700).ConfigureAwait(false);
                await ClickFirstAsync(LeaveOnly).ConfigureAwait(false);
            }
        }
        catch (PlaywrightException)
        {
            // Closing the browser, which follows, leaves the meeting too.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_browser is not null)
            {
                await _browser.CloseAsync().ConfigureAwait(false);
            }
        }
        catch (PlaywrightException)
        {
        }

        _playwright?.Dispose();
    }

    protected abstract bool IsAppHost(string host);

    /// <summary>What it means that the app sent the guest to a page outside its own hosts before letting it in.</summary>
    protected virtual RoomState StateElsewhere(Uri url) => RoomState.SignInRequired;

    /// <summary>Clicks the first visible, enabled control in <paramref name="selectors"/>; false when there is none.</summary>
    protected async Task<bool> ClickFirstAsync(string[] selectors)
    {
        foreach (var selector in selectors)
        {
            var control = _page!.Locator(selector).First;
            try
            {
                if (await control.IsVisibleAsync().ConfigureAwait(false) && await control.IsEnabledAsync().ConfigureAwait(false))
                {
                    await control.ClickAsync(new LocatorClickOptions { Timeout = 3000 }).ConfigureAwait(false);
                    return true;
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException && !_page.IsClosed)
            {
                // It moved or vanished between the check and the click: try the next one.
            }
        }

        return false;
    }

    private RoomState State(PageReading page)
    {
        if (_entered)
        {
            if (page.InCall || page.CaptionsShown)
            {
                _callGoneSince = null;
                return RoomState.InMeeting;
            }

            _callGoneSince ??= DateTimeOffset.UtcNow;
            return EndedText.IsMatch(page.Text) || DateTimeOffset.UtcNow - _callGoneSince > TimeSpan.FromSeconds(20)
                ? RoomState.Ended
                : RoomState.InMeeting;
        }

        if (DeniedText.IsMatch(page.Text))
        {
            return RoomState.Denied;
        }

        if (LobbyText.IsMatch(page.Text))
        {
            return RoomState.Lobby;
        }

        if (page.InCall)
        {
            _entered = true;
            return RoomState.InMeeting;
        }

        return NeedsOwnerText.IsMatch(page.Text) ? RoomState.NeedsOwner : EndedText.IsMatch(page.Text) ? RoomState.Ended : RoomState.Joining;
    }
}

internal sealed record PageReading(bool InCall, bool CaptionsShown, List<Caption> Captions, int[]? Screen, string Text);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PageReading))]
internal sealed partial class RoomJson : JsonSerializerContext;
