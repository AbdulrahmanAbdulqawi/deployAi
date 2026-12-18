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
- [ ] 5. Add app wizard (do this after 6: on 2026-12-18 another session was adding project uploads to it; check it has finished)
- [x] 6. App > Activity and release history
- [ ] 7. App > Troubleshoot
- [ ] 8. App > Domains (connect and buy)
- [ ] 9. App > Settings
- [ ] 10. Health
- [ ] 11. Settings > Connections
- [ ] 12. Settings > Notifications and Account
- [ ] 13. Last look: dialogs, toasts, empty states, leftover hardcoded colours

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
