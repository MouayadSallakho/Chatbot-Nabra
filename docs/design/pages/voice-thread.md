# Nabra · Voice Thread

Effective 2026-12-12 for the local design branch. This is the visual update to the earlier Calm Glass reference. The existing permission, routing, localisation and delivery contracts still apply.

## Direction

An agent should see who needs help first. A marketer should see who is eligible and why someone was excluded. The two interlocking speech forms at sign-in echo the existing mark and represent the exchange between an AI assistant and the team.

Three studies used the same entry and conversation views in Arabic and English. The ink navigation with cobalt actions retained labels and a visible current location. The wine study placed more emphasis on typography. The compact graphite study left more room for conversation at the cost of discoverability. Use the first direction for wide workspaces and keep the compact rail at intermediate widths. These are design judgements, with no claimed conversion or task-time improvement.

Reference themes included [inbox hierarchy](https://dribbble.com/), [command interfaces](https://21st.dev/), [material and colour](https://ru.pinterest.com/), [responsive motion](https://gsap.com/docs/v3/GSAP/gsap.matchMedia%28%29/) and [transmission and lighting](https://threejs.org/examples/webgl_materials_physical_transmission.html). No external component runtime, WebGL canvas or downloaded design is required.

## Entry

- The shared frame covers sign-in, registration, recovery, invitation and workspace selection. At 60rem and above it places the form at the reading start and the illustration at the opposite edge. On small screens the form comes first.
- The branded WebP in `frontend/public/media/voice-thread.webp` is original generated artwork encoded for this project. The image is decorative. All instructions and the product name are real text or the existing accessible lockup. If the art fails the form still works.
- A single 800ms arrival plays on the illustration on the first entry frame only. Reduced motion skips the animation. No timer gates the form. Never move or hide a focused field during the animation.
- Reuse the local Geist and IBM Plex Sans Arabic fonts, the existing signature geometry and optical RTL alignment. Keep the primary action visible when validation fails. Preserve password-manager behaviour and invitation state.

## Shared surfaces

Use semantic custom properties from `frontend/src/styles/_tokens.scss`. Light surfaces use paper and white, dark surfaces use ink. Cobalt marks the primary action. Orange marks the second voice. Text and controls never rely on orange alone. Keep a distinct label for each sender, severity and delivery state. Use the raised panel tokens for menus and dialogs. The existing glass variable names are compatibility hooks.

Keep sparse screens readable with a clear title, one line of context when useful and actions adjacent to the heading. Reuse semantic table headings, logical spacing, compact segmented controls and permission-aware empty states. Use visible focus, touch targets, direction-aware icons and tabular digits where values change.

The chat widget still honours the workspace accent when it passes the contrast tests on both ground and panel. The public page has a separate theme preference from the authenticated dashboard. Do not copy the administrator's personal theme to a customer.

## Shell and priorities

- From 1280px use a 236px navigation column. From 992 through 1279 use the icon rail with tooltips. Below that keep the mobile top and bottom bars. Navigation can scroll independently. The selected destination moves into view without moving focus.
- Daily work, AI & channels, Insights and Administration are translated labels over the existing group IDs. The sidebar, mobile menu and command palette keep the same access checks. The palette finds destinations. Customer and message search stay inside their authorised screens.
- Overview has separate links to first replies past their target and the current member's conversations. A request for human attention can have received a reply. Never reuse that count as the overdue total.

## Conversation controls

- Offer four queue views in balanced rows. Opening a queue never selects a conversation on behalf of the reader. Show the total matching the query and the unread count only on the current page. Suppress the summary while loading, on error, when empty and without access.
- The overdue endpoint orders by opening customer message, oldest first. Open the first item on the current page explicitly and preserve route parameters. Free-text searches are kept inside the list and stay out of URLs.
- At 1440 × 820 or larger, show customer details by default. On smaller laptops prioritise the transcript. A saved open or closed preference wins. Private notes have a labelled, distinct background and their own form. The customer composer remains separate.
- Keep handoff, AI failure, uncertain delivery, assignment history, tags and triage available. Do not silently retry an uncertain external delivery.

## Marketing

The journey gallery reads the tenant's catalogue. Campaign managers can prepare a draft in one action. A draft begins with the chosen journey, language suggestion, channel and delay. Opening a journey never saves, approves or delivers. The editor's journey selector remains available. The list, permission checks, withdrawal logic, independent approvals, frequency caps, quiet hours, control groups and simulation endpoints remain authoritative.

Keep eligibility next to the name and reason, including a withdrawal after approval. Keep the stock waitlist separate from marketing consent. At review time a skipped recipient with no attempts has received nothing, even when the campaign was approved.

## Verification

Run the repository's frontend checks and the one-worker Chrome journeys against a disposable loopback stack. Use the local AI stand-in, Mailpit and a writable local Reports__Storage__RootPath. Test both configured languages. Never store session files, invitation links or screenshots containing real customer data in the repository. Check the visible last message on a 1280 × 720 laptop, especially with a human composer. For narrow screens check list-to-thread navigation, the return path, long labels and the keyboard-safe composer.
