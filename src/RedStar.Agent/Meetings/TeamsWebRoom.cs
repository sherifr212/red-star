using System.Text.RegularExpressions;

using Microsoft.Playwright;

namespace RedStar.Agent.Meetings;

/// <summary>A Microsoft Teams meeting on the Teams web page. See <see cref="WebMeetingRoom"/> for what it may touch.</summary>
/// <remarks>
/// Teams documents none of its page structure. The <c>data-tid</c> values come from the open-source projects archived under
/// <c>docs/research/meeting-notes</c>; when Teams changes, fix the lists here and the page in <c>TeamsWebRoomTests</c>.
/// </remarks>
internal sealed partial class TeamsWebRoom(string browserChannel, bool headless = false, Func<IBrowserContext, Task>? prepare = null)
    : WebMeetingRoom(browserChannel, headless, prepare)
{
    private static readonly string[] ContinueInBrowser =
    [
        "button[data-tid='joinOnWeb']", "button[aria-label='Join meeting from this browser']", "button[aria-label='Continue on this browser']",
        "button[aria-label='Join on this browser']", "button:has-text('Continue on this browser')",
    ];

    private static readonly string[] ContinueWithoutDevices = ["button:has-text('Continue without audio or video')"];

    private static readonly string[] MoreMenu = ["button[id='callingButtons-showMoreBtn']", "button[data-tid='more-button']"];
    private static readonly string[] LanguageMenu = ["div[id='LanguageSpeechMenuControl-id']"];

    // Excludes the state in which a click would turn captions off.
    private static readonly string[] CaptionsOn =
        ["[id='closed-captions-button']:not([data-tid='closed-captions-button-on']):not([aria-checked='true']):not([aria-pressed='true'])"];

    protected override string AppName => "Teams";

    protected override string GuestNameInput => "input[data-tid='prejoin-display-name-input'], input[placeholder='Type your name']";

    protected override IReadOnlyList<string[]> BeforeName { get; } = [ContinueInBrowser, ContinueWithoutDevices];

    // Their labels name what a click does, so a match means the device is on now. Matched from the start (^=), because
    // "Unmute mic" contains "mute mic".
    protected override string[] CameraOff { get; } = ["[aria-label^='Turn camera off' i]", "[title^='Turn camera off' i]"];

    protected override string[] MicrophoneOff { get; } = ["[aria-label^='Mute mic' i]", "[title^='Mute mic' i]"];

    protected override string[] JoinNow { get; } = ["button[data-tid='prejoin-join-button']", "button:text-is('Join now')", "button:text-is('Ask to join')"];

    // Never 'hangup-end-meeting-button', which would end the meeting for everyone.
    protected override string[] Leave { get; } =
    [
        "button[data-tid='hangup-main-btn']", "button[data-tid='hangup-leave-button']", "button[data-tid='hangup-button']",
        "button[data-tid='anon-hangup-button']", "button[data-tid='call-hangup']", "#hangup-button",
    ];

    protected override string[] LeaveOnly { get; } = ["[data-tid='hangup-leave-button']"];

    protected override string PageParts => """
        visible => {
          const inCall = visible("button[data-tid^='hangup-'], button[data-tid='anon-hangup-button'], button[data-tid='call-hangup'], #hangup-button");
          const panel = visible("[data-tid='closed-caption-renderer-wrapper'], [data-tid='closed-caption-v2-window-wrapper'], [data-tid='closed-captions-renderer'], [data-tid='closed-caption-v2-virtual-list-content']");
          const captions = [];
          for (const text of document.querySelectorAll("[data-tid='closed-caption-text']")) {
            if (!text.checkVisibility()) continue;
            let author = null;
            for (let el = text.parentElement, up = 0; el && !author && up < 8; el = el.parentElement, up++) {
              author = el.querySelector("[data-tid='author'], .ui-chat__message__author");
            }
            captions.push({ speaker: author ? author.innerText : '', text: text.innerText });
          }
          return { inCall, panel, captions };
        }
        """;

    /// <summary>By the stream type Teams gives it. Cameras have another type and never match.</summary>
    protected override string SharedScreenVideo => """
        [...document.querySelectorAll("[data-stream-type='ScreenSharing']")].map(e => e.matches('video') ? e : e.querySelector('video')).find(v => v && v.videoWidth > 0 && v.readyState >= 2)
        """;

    protected override Regex LobbyText => Lobby();

    protected override Regex DeniedText => Denied();

    protected override Regex EndedText => Ended();

    protected override Regex NeedsOwnerText => NeedsOwner();

    public override async Task ShowCaptionsAsync(CancellationToken cancellationToken)
    {
        // Pinned to the toolbar, in the More menu, or (older layout) in its language submenu.
        if (await ClickFirstAsync(CaptionsOn).ConfigureAwait(false) || !await ClickFirstAsync(MoreMenu).ConfigureAwait(false))
        {
            return;
        }

        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        if (!await ClickFirstAsync(CaptionsOn).ConfigureAwait(false) && await ClickFirstAsync(LanguageMenu).ConfigureAwait(false))
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            await ClickFirstAsync(CaptionsOn).ConfigureAwait(false);
        }

        await Page.Keyboard.PressAsync("Escape").ConfigureAwait(false); // closes the menu
    }

    protected override bool IsAppHost(string host) => MeetingInviteReader.IsTeamsHost(host);

    [GeneratedRegex(@"let you in|know you['’]re waiting|waiting for (someone|the organi[sz]er)|when the meeting starts", RegexOptions.IgnoreCase)]
    private static partial Regex Lobby();

    [GeneratedRegex(@"request to join (was|has been) (denied|declined)|request to join timed out|denied (your request|entry|access)|weren['’]t (let in|admitted)|can['’]t join (this|the) meeting|(no one|nobody) (responded|let you in)|couldn['’]t find this meeting|link isn['’]t valid", RegexOptions.IgnoreCase)]
    private static partial Regex Denied();

    [GeneratedRegex(@"meeting has (ended|been ended)|call ended|you left the meeting|been removed|removed from (the|this) meeting", RegexOptions.IgnoreCase)]
    private static partial Regex Ended();

    [GeneratedRegex(@"captcha|characters you see|not a robot|security check|you['’]re human|verify you['’]re|enter (the|your) code|verification code|one-time (passcode|code)", RegexOptions.IgnoreCase)]
    private static partial Regex NeedsOwner();
}
