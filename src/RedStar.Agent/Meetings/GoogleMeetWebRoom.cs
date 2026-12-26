using System.Text.RegularExpressions;

using Microsoft.Playwright;

namespace RedStar.Agent.Meetings;

/// <summary>A Google Meet meeting on the Meet web page. See <see cref="WebMeetingRoom"/> for what it may touch.</summary>
/// <remarks>
/// <para><b>Page structure.</b> Google documents none of it. Labels a person hears from a screen reader come first here,
/// and Meet's generated class names (<c>nMcdL</c>, ...) only make the captions' parts more certain. The sources are archived under
/// <c>docs/research/meeting-notes</c>; when Meet changes, fix the lists here and the page in <c>GoogleMeetWebRoomTests</c>.</para>
/// <para><b>Refusals.</b> Meet turns many automated guests away before anyone is asked ("You can't join this video call"),
/// and hosts can switch asking to join off. Both are final: the agent never signs in to get around them.</para>
/// </remarks>
internal sealed partial class GoogleMeetWebRoom(string browserChannel, bool headless = false, Func<IBrowserContext, Task>? prepare = null)
    : WebMeetingRoom(browserChannel, headless, prepare)
{
    private static readonly string[] ContinueWithoutDevices = ["button:has-text('Continue without microphone and camera')"];

    // Only notices with nothing to decide.
    private static readonly string[] Notice = ["button:text-is('Got it')", "button:has(:text-is('Got it'))"];

    // Its label names what a click does; when captions are on it reads "Turn off captions".
    private static readonly string[] CaptionsOn = ["button[aria-label^='Turn on captions' i]"];

    protected override string AppName => "Google Meet";

    protected override string GuestNameInput => "input[aria-label='Your name'], input[aria-label='Enter your name'], input[placeholder='Your name']";

    protected override IReadOnlyList<string[]> BeforeName { get; } = [ContinueWithoutDevices, Notice];

    protected override string[] CameraOff { get; } = ["[aria-label^='Turn off camera' i]"];

    protected override string[] MicrophoneOff { get; } = ["[aria-label^='Turn off microphone' i]"];

    // :text-is matches only the innermost element, and Meet puts a button's text in a span.
    protected override string[] JoinNow { get; } =
    [
        "button:has(:text-is('Ask to join'))", "button:text-is('Ask to join')", "button:has(:text-is('Join now'))", "button:text-is('Join now')",
    ];

    // For a guest this leaves at once; "end the call for everyone" is offered to hosts only, in a dialog never answered here.
    protected override string[] Leave { get; } = ["button[aria-label='Leave call' i]"];

    /// <remarks>
    /// The captions region may be missing while nobody speaks, so the button's state counts too. Each child of the region
    /// is one speaker's turn: the name, then the text, which grows while they talk (<see cref="TurnTracker"/>).
    /// </remarks>
    protected override string PageParts => """
        visible => {
          const inCall = visible("button[aria-label='Leave call' i]");
          const panel = visible("[role='region'][aria-label='Captions' i], button[aria-label^='Turn off captions' i], button[aria-label='Captions and translation' i][aria-pressed='true']");
          const captions = [];
          for (const region of document.querySelectorAll("[role='region'][aria-label='Captions' i]")) {
            if (!region.checkVisibility()) continue;
            const known = region.querySelectorAll('.nMcdL');
            for (const turn of known.length ? known : region.children) {
              const speaker = turn.querySelector('.NWpY1d') ?? turn.querySelector('span');
              const text = turn.querySelector('.ygicle') ?? [...turn.children].filter(e => e.matches('div') && !e.querySelector('img')).at(-1);
              if (speaker && text && !text.contains(speaker)) captions.push({ speaker: speaker.innerText, text: text.innerText });
            }
          }
          return { inCall, panel, captions };
        }
        """;

    /// <remarks>
    /// Meet gives a shared screen a participant tile of its own and labels only that one as a presentation. Without the label
    /// nothing is captured: missing a slide is better than photographing a face. Text counts only inside the tile, and
    /// controls next to it only while they can't belong to another tile, the toolbar or the captions.
    /// </remarks>
    protected override string SharedScreenVideo => """
        (() => {
          const presentation = /\(presentation\)|['’]s presentation\b/i;
          for (const tile of document.querySelectorAll('[data-participant-id]')) {
            const video = [...tile.querySelectorAll('video')].find(v => v.videoWidth > 0 && v.readyState >= 2 && v.checkVisibility());
            if (!video || tile.querySelector('[data-participant-id]')) continue;
            let scope = tile;
            for (let el = tile.parentElement; el && el !== document.body; el = el.parentElement) {
              if (el.querySelectorAll('[data-participant-id]').length !== 1 || el.querySelector("[role='region'], [aria-label='Leave call' i]")) break;
              scope = el;
            }
            const labels = [...scope.querySelectorAll('button[aria-label]')].map(e => e.ariaLabel);
            for (const el of [tile, ...tile.querySelectorAll('*')]) {
              labels.push(el.ariaLabel ?? '', [...el.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join(''));
            }
            if (labels.some(l => presentation.test(l))) return video;
          }
        })()
        """;

    protected override Regex LobbyText => Lobby();

    protected override Regex DeniedText => Denied();

    protected override Regex EndedText => Ended();

    protected override Regex NeedsOwnerText => NeedsOwner();

    public override async Task ShowCaptionsAsync(CancellationToken cancellationToken)
    {
        await ClickFirstAsync(Notice).ConfigureAwait(false); // it can cover the toolbar
        if (await ClickFirstAsync(CaptionsOn).ConfigureAwait(false))
        {
            return;
        }

        // Another layout has a "Captions and translation" button that opens a panel, and Meet's own shortcut "c" for the
        // captions. Pressed only while they are off and no field has the focus, so it can never become text.
        if (await Page.EvaluateAsync<bool>("""
            () => !!document.querySelector("button[aria-label='Captions and translation' i][aria-pressed='false']")?.checkVisibility()
              && !document.activeElement?.closest("input, textarea, [contenteditable], [role='textbox']")
            """).ConfigureAwait(false))
        {
            await Page.Keyboard.PressAsync("c").ConfigureAwait(false);
        }
    }

    protected override bool IsAppHost(string host) => MeetingInviteReader.IsGoogleMeetHost(host);

    // Meet sends guests it doesn't want to its product page or an "unusual traffic" check instead of a sign-in.
    protected override RoomState StateElsewhere(Uri url) =>
        url.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) ? RoomState.SignInRequired : RoomState.Denied;

    [GeneratedRegex(@"asking to (join|be let in)|when someone lets you in|wait until a meeting host|waiting for the host", RegexOptions.IgnoreCase)]
    private static partial Regex Lobby();

    // "You left the meeting" is only looked for before the guest was let in, when it is how Meet words some refusals.
    [GeneratedRegex(@"can(['’]t|not) join this (video )?call|denied your request to join|request to join was denied|no one (has )?responded to your request|you left the meeting|check your meeting code|invalid video call name|meeting code (has expired|isn['’]t valid)|meeting code (that )?you entered doesn['’]t|problem connecting to this video call", RegexOptions.IgnoreCase)]
    private static partial Regex Denied();

    [GeneratedRegex(@"(call|meeting) has ended|ended the (call|meeting)|you left the meeting|been removed from the meeting", RegexOptions.IgnoreCase)]
    private static partial Regex Ended();

    // Agreeing to be recorded is the owner's decision, so that notice is theirs to answer.
    [GeneratedRegex(@"captcha|not a robot|unusual traffic|verification code|(meeting|call) is being (recorded|transcribed|captured)", RegexOptions.IgnoreCase)]
    private static partial Regex NeedsOwner();
}
