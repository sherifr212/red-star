# Meeting notes: research and decisions

What was looked up in December 2026 to build `redstar-agent meeting`, what it said, and what was decided from it.

## The archive

| File | What it is |
| --- | --- |
| `sources.txt` | Every page, by name and address |
| `manifest.tsv` | For each: when it was fetched, HTTP status, size, SHA-256 and the final address. Failed fetches are listed too |
| `sources/` | The pages exactly as received. **Only on the machine that fetched them**: git-ignored, because most are other people's copyrighted pages and this repository has a public host |
| `archive.sh` | Fetches what is missing; it never overwrites a snapshot. `sha256sum sources/<file>` checked against the manifest shows that a snapshot is unchanged |

Limits of the record:

- The pages were searched for the passages that matter, not read from start to end.
- Web searches gave short generated summaries that weren't saved. They were used to find pages. Two claims rest only on
  such a summary: that anonymous guests can turn on captions (`blog-anonymous-captions` refused the download, HTTP 403),
  and that the automatic-block policy was rolling out in autumn 2026.
- Some saved pages turned out not to be needed (for example `lmstudio-server`, from before the Claude Code decision).

## Attending: a visible guest in a browser (the owner's choice)

- Teams labels external bots. By default they wait in the lobby until an organizer admits them; an organization can
  block them outright. Unregistered ones are listed under "Suspected threats" (`ms-manage-external-bots`).
- Microsoft's registration program for bots is full and has no onboarding yet (`ms-bot-identification`).
- So the notetaker gives its name as an AI notetaker, hides nothing and takes a refusal as final.
- Teams drops guests from the lobby after 30 minutes, and some meetings ask for an e-mailed code or a sign-in
  (`ms-join-no-account`). The owner enters codes; the notetaker never signs in.
- Teams doesn't save captions (`ms-captions-support`), so they are collected live.
- Teams doesn't document its page structure. The selectors come from `gh-captions-saver-script`,
  `gh-semaje-selectors`, `gh-meeting-bot-teams`, `gh-tfl-1554` and, for shared screens, `gh-vibeconf-812` (one
  project's report). No code was copied. **They have not been tried on a real meeting yet.**

## Google Meet

Looked up on 2026-12-24, when Meet was added.

- **Way in: the same visible guest.** Someone without a Google account enters a name and asks to join, and a person in the
  meeting lets them in (`google-meet-join`). The transcripts API (`google-meet-rest-artifacts`) needs the owner's Google sign-in
  and gives a transcript after the meeting, so it doesn't fit the rules or live help.
- **Refusals are likely.** A host can switch asking to join off, which also turns note-taking bots away automatically
  (`google-meet-safety`). Bot projects report "You can't join this video call" for guests that aren't signed in
  (`gh-attendee-meet-ui`, `gh-semaje-meet-driver`). They work around it by signing in; this agent doesn't.
- **Captions** sit in a region labelled "Captions", one block per speaker turn that is rewritten as it grows
  (`blog-anand-meet-captions`, `gh-anand-meet-fixture`). One layout has a "Captions and translation" button and the
  shortcut `c` (`gh-attendee-meet-ui`).
- **Shared screens.** Only the presentation's tile is labelled as one; projects that guessed by size captured cameras
  (`gh-meetloaf-16`, `gh-aws-lma-1061`). So without the label nothing is captured.
- That Meet cuts the beginning of a very long turn is an assumption, handled in case it does.
- No code was copied. **None of this has been tried on a real Google Meet meeting yet.**

## Getting the invitation: four ideas

Scores are 1 (bad) to 5 (good) and are judgments, not measurements. The weights put the owner's rules first.

| | Weight | A. Owner hands it over (link, `.eml`, `.ics`) | B. Outlook calendar through Microsoft Graph | C. Gmail API | D. IMAP |
| --- | --- | --- | --- | --- | --- |
| Exposure of private mail | 25 | 5: one invitation | 3: the whole calendar | 2: all mail | 1: all mail |
| Fits "read only" | 25 | 5: reads one file | 4: a read-only permission exists | 4: a read-only scope exists | 2: Gmail's only IMAP scope is full access |
| Setup | 15 | 5: none | 2: app registration, sign-in | 1: Google Cloud project, restricted scope | 3: server and credentials |
| Works with any mailbox | 15 | 5 | 2: Microsoft only | 2: Google only | 4 |
| Automatic | 10 | 1: the owner acts each time | 5 | 5 | 4 |
| Reliable | 10 | 5: nothing can expire | 4: tokens | 4: tokens | 3: mail formats, tokens |
| **Weighted (of 100)** | | **92** | **65** | **57** | **50** |

Side effects and consequences:

- **A** keeps no credentials and can't be used to read other mail. Its cost is one manual step per meeting.
- **B** `Calendars.Read` needs no admin consent by default (`ms-graph-permissions`), though an organization may still
  require approval. A stored token becomes something to protect.
- **C** `gmail.readonly` is a restricted scope with a verification process for published apps (`google-gmail-scopes`).
- **D** Gmail's IMAP scope is `https://mail.google.com/`, which also allows sending and deleting (`google-imap`).

**Decision: A.** It wins unless "automatic" outweighs everything else. B is the next step if handing invitations over
becomes tiresome. What others learned shaped A's reader: invitations arrive as inline `text/calendar` parts, not only as
attachments (`gh-ics-extract`), and the link may be in a vendor property, the location or the description
(`gh-allodia-324`).

## The feature package

Comparable assistants offer catch-up for latecomers, questions during and after the meeting with cited sources,
suggested questions, and action items (`ms-copilot-meetings`, `blog-otter-itpro`, `blog-zapier-assistants`).

| Included | Left out, and why |
| --- | --- |
| Notes, decisions, action items, open questions, all citing their lines | Posting, reacting, speaking: rule 3 |
| `,missed`, `,mine`, `,suggest`, free questions during and after | Sending follow-ups, task or CRM integrations: rules 1 and 2 |
| An alert when the owner's name is said | Shared or web-hosted notes: rule 1 |
| Shared screens read and kept; the owner's own pictures | Audio and video recording: not needed, and more intrusive |

## Claude Code and input that isn't text

- Claude Code takes images as base64 blocks in `--input-format stream-json` (`claude-code-streaming-input`); JPEG, PNG,
  GIF and WebP (`claude-vision`).
- None of the six saved Claude pages mentions audio input, so speech reaches Claude as Teams' captions. Local
  speech-to-text would be the way to work without captions.
- What Claude Code processes goes to Anthropic. Retention is 30 days for consumer accounts that opted out of model
  improvement and for standard commercial accounts, and 5 years for consumer accounts that allow it
  (`claude-code-data-usage`).
