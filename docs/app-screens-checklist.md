# DeployAt's own screens: shop-sign pass

Working list for the loop that takes the signed-in app to the landing page's "Shop sign" look, one
screen per round. Each round: restyle, fix what would confuse a non-technical user, add tests, check
at 1280 / 820 / 375 px in a browser, tick it off here.

## Rules for every round

- Shared looks live in `client/src/styles/_tokens.scss` and the shared components. A screen's own
  stylesheet only lays things out.
- **Green is go, red is stop.** Main buttons in the app are green. Tomato is for the logo and the
  awning; inside the app red only ever means "failed" or "delete".
- "Could not check" stays colourless with a dashed edge. Nothing else uses a dashed edge.
- Sentence case. No capitals-with-spacing labels.
- Say what happened and what to do next. Never call a failed publish "updated".
- Touch targets at least 42px; text contrast at least 4.5:1; no sideways scrolling at 375px.

## Screens

- [x] 1. Shared frame (tokens, type, buttons, fields, badge, side bar, phone bar) and **Your apps**
- [x] 2. Sign in and the GitHub callback page
- [x] 3. App page: header, tabs and Overview
- [x] 4. Publish view (progress, failure, fix flow)
- [x] 5. Add app wizard
- [x] 6. App > Activity and release history
- [x] 7. App > Troubleshoot
- [x] 8. App > Domains (connect and buy)
- [x] 9. App > Settings
- [x] 10. Health
- [x] 11. Settings > Connections
- [x] 12. Settings > Notifications and Account
- [x] 13. Last look: dialogs, toasts, empty states, leftover hardcoded colours

## Found on the way

Things noticed that are not a matter of looks, kept here so they are not lost.

- There are no Terms of Service or Privacy Policy pages. Sign in had two links that went nowhere; they
  are gone until the pages exist.
- Fixed in round 2: pressing Cancel on GitHub answered with validation JSON; Sign out did nothing while
  the server was down, and left the app list behind for the next person on that tab; a link to an app
  (from an email, say) was forgotten by signing in.
- Publishing a .NET server on Coolify commits DeployAt's own Dockerfile to the branch with no question
  asked, so no page may say "we never change your project without asking".
- Fixed in round 3: a failed publish took the app's address off its page and said it had never been
  online, though the version before it was still up; an app that could not be loaded stayed a grey
  skeleton; a history that could not be read was shown as "New"; "Live site preview" was an empty box.
- The Overview tab no longer says "Connected" or "Configured" beside a service: nothing had checked it.
- `app-ui-notice` is the shared note above a screen, and `core/utils/publish-state.ts` holds the words
  for what the last publish did. Use both in later rounds (Activity still has its own "3h ago").
- "Skipped" now reads "Nothing new", in the badge and in Activity; `publishWord` holds the word for each ending.
- Fixed in round 4: trying again kept showing the publish that had failed; the second publish in one visit,
  and any publish whose live connection dropped, never left "In progress"; a stopped publish spun for ever; a
  website and a server on one Coolify shared one name, one status and one log (the API now says which part
  each update is about); the progress percentages were made up; "restore at any time" was promised to apps
  that had never worked.
- `core/utils/part-name.ts` names a part by its role and `core/utils/failure-words.ts` says a failure in plain
  words. Use both in Activity and Troubleshoot. Troubleshoot is the last user of `shared/provider-status-card`.
- The fix flow (`shared/deployment-repo-changes-flow`) is shared with the setup files in the wizard and the
  checks in Troubleshoot; its words were settled in round 4.
- After round 4 every inside page (Activity, Domains, Troubleshoot, Settings, Health, Connections,
  Notifications, Account) was moved to one look: `app-ui-section` is the card with an icon, a heading and a
  plain sentence, and `styles/_rows.scss` holds what goes inside it (`ui-rows`, `ui-chip`, `ui-note`,
  `ui-field`, `ui-switch`...). Use them; do not style a card on a page. Later rounds are for the words and the
  behaviour of each page.
- Fixed in the same pass: a failed load was shown as an answer. Activity said "No deploys yet", Connections
  said "Not connected", Settings said "No settings yet" or stayed grey, Notifications showed switches nobody
  had read, and a part with an unknown state pulsed as "...". Each now says it could not be loaded or checked.
- Fixed in round 6: Activity stopped at the newest 20 publishes without saying so; every old failed publish
  had a Restore button that would have rolled back an app that had moved on (Activity has none now: pick a
  version from the list, or open the last failed publish); the publish page offered the same from an old
  publish; a version that cannot be gone back to had no button and no reason; a restore that did nothing was
  announced as done. `core/utils/change-title.ts` names a change (merged pull requests by what they changed).
- Fixed in round 6 (the Add app wizard): a project list that failed to load looked like an empty account;
  going to connect a provider and coming back lost the chosen project; the first press of "Yes, deploy it"
  with no provider connected did nothing; answering "pages or server?" changed nothing on screen; a plan that
  could not be read handed the user a form instead of "Try again"; the step bar jumped from 1 to 3; the plan
  named a Node.js version nobody had detected; the plan said "your Coolify server" to people on DeployAt's
  own; the app pictures were white on white, here and on Your apps.
- `.ui-choices` / `.ui-choice` (in `_rows.scss`) are the pick-one tiles. Use them in later rounds.
- `shared/readiness-scorecard` is left only on Troubleshoot now, and still has its old look (round 7).
- On the manual path a new Coolify app still needs "Create it" before "Continue". DeployAt could create it
  when the app is added.
- Fixed in round 7 (Troubleshoot): "See what is wrong" led to "Not checked yet on this visit", though the hourly
  check had already found the problem; the page showed the newest publish that had *worked*, so a failed one was
  explained with an older log; a website and a server on one Coolify shared one log; "Check it now" looked only at
  the server on Coolify and left out settings, errors while running, sign-ins and web addresses; anything that
  failed to load read as "nothing yet"; the files section opened shut while files were missing; and on a phone the
  open tab could be out of sight in the tab row. The old check panel, provider card and readiness scorecard are gone.
- For Health (10): `core/utils/check-words.ts` has the plain words for every check; use it there too.
- Server side, not changed: `website.spa_shell` warns about a plain HTML page that has no scripts. The page tells
  people to open it and look, but the check itself should know a static site from an app.
- Fixed in round 8 (Domains): the page stayed on its first step until it was reloaded by hand (it now looks again
  every ten seconds while an address is being set up); Remove acted on one press and hid the server's reason when
  it refused; a list that failed to load said "No domain yet"; adding an address twice listed it twice; the record
  to add stayed on screen after it had been found; apps on Vercel or Railway were offered an address that could
  never be connected; a purchase nobody answered read as a failed one; an app without a website could have its
  address put on the database. The server's messages about records and certificates are in plain words now, which
  also changes the emails that carry them.
- Server side, not changed: removing an address does not take it off the app on Coolify. The page tells people to
  take away their record as well.
- `shared/dns-connect` is also on Connections (11): its words, and the help for Cloudflare keys, wait for that round.
- Fixed in round 9 (App > Settings): the page opened with folders and commands before the settings people come for,
  and had no way to jump down it; a saved setting never said the app does not have it until the next publish; saving
  one setting threw away what was half typed in another; "Look for missing settings" said nothing when nothing was
  missing; after a rename the header kept the old name and the page still said it was unsaved; Restart did not warn
  that newer code on the branch goes online with it; both database boxes were ticked whatever the code uses; Delete
  said it "unlinks" things when it deletes the databases and everything in them, and the server's reason for refusing
  vanished with the message. A timer now reads "every day at 08:00" (`core/utils/cron-words.ts`).
- Fixed in round 10 (Health): "Check everything now" queued the work and then showed nothing, so its answers only
  came with a reload (the page now follows it, says how many apps are done, and says so when it takes too long); the
  problems were in developer words and led nowhere (each app now names them plainly and leads to its Troubleshoot
  page); an app that was never published counted as one we failed to check; "0 needing attention" was green even when
  nothing could be checked; nothing said when the hourly look was late. Server: an answer that the latest run did not
  repeat stayed in `GET /api/fleet/health` for a week, so an app that had gone online still read "not online yet",
  here and on Troubleshoot. `checkSince` in `core/utils/check-words.ts` holds the "since when" sentence for both.
- Fixed in round 11 (Connections): a mistyped server address answered "Something went wrong on our side"; the reason
  a connection was refused vanished with the message; changing the name while updating a token made a second connection
  and left the broken one in place, and only the first server was ever listed; a new server given a name in use took
  over the other one's apps; removing storage said apps go back to saving on their own disk, which they do not (they
  keep their keys, and move to the next storage connected); a refused removal did not say which apps still use the
  server (it names them now); a second storage could be connected although that stops new apps getting any; someone on
  DeployAt's own servers was told to connect one; a broken Vercel account sat behind a fold; every section said "Not
  connected" while it was still loading. The steps for a Coolify, Hetzner, Cloudflare and Porkbun key are written out in
  order, from each company's current help pages, but were not followed on a real account.
- Server side, not changed: removing a storage connection also deletes the record of which apps use it, so the next
  publish sets them up on whatever storage is connected then. The page warns about it; asking first would be better.
- Fixed in round 12 (Notifications and Account): the page said emails go to the address on your GitHub account, also to
  people GitHub gave us no address for and where no email is set up, and then nothing arrives (it says which now); a
  switch whose change was refused stayed where it was moved to; a publish the person cancelled was emailed as a failure;
  the emails said "publish partially succeeded"; Account said "Connected" without anything having checked; when the saved
  GitHub App could not be loaded, pressing Save wiped its App ID; one press threw away a key GitHub cannot show again.
  The key is now chosen as the file GitHub downloads, with pasting as the second way.
- The opened form inside a section is `ui-form` (and `ui-form__steps`) in `_rows.scss`, shared by Connections and Account.
- Open: emails reach only people with a public email on GitHub (sign-in would have to ask for `user:email`); the
  production compose file passes no `Email__*` settings; there is no way to delete a DeployAt account.
- Fixed in round 13 (last look): an error message vanished after three and a half seconds, though it was often the only
  thing that said what went wrong (it stays now until it is closed or its page is left, says the same thing only once,
  and sits above the phone bar); a question box left the keyboard on the page behind it, so Enter pressed the same Delete
  again and Escape did nothing (it is a real `<dialog>` now and opens on the button that changes nothing); the three-dots
  menu could open past the bottom of the screen and could not be used from the keyboard; every browser tab was called
  "DeployAt"; Overview said an app "has no address" when the address could not be read. Styles, colours and parts nothing
  used are gone from `styles/` and `shared/ui`.
- `ToastKind` (in `shared/ui/toast/toast.service.ts`) holds the kinds of message. Good news leaves by itself; use
  `error` only for what someone has to read.
