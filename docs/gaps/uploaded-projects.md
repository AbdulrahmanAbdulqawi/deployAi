# Uploaded projects

## How it works (2026-12-18)

Someone without a GitHub repository can upload their project as a zip or pick its folder, which the browser
zips. DeployAt keeps it in its own bucket; no GitHub repository is made.

Coolify cannot build from a bucket, but it clones any https git address. So an upload is stored as real git
objects (`UploadRepository`) and served read-only at `{App__ApiUrl}/api/git/<secret>/<id>.git`. Inside DeployAt
it is the repository `_uploads/<id>`; an underscore cannot occur in a GitHub login, so it never collides with
one. `UploadAwareGitHubService` and `UploadAwareTreeReader` answer for it, which is why detection, commit pinning,
generated files, restore and the Claude fix work on an upload without knowing it is one.

- A new version is merged with the changes DeployAt committed, and replaces them where both touched a file; the
  user is told which.
- `.env` files and the like are left out and named, so the user sets those values in Settings.
- A change DeployAt would offer as a pull request (a worker's build stage, a compose app's Dockerfile) is listed
  on the app's Overview with a button to add it.
- An upload no app uses is deleted after seven days (`UploadCleanupJob`).
- The operator must set the five `Uploads__*` settings. With none, uploading is not offered; with some, DeployAt
  refuses to start and names the missing ones.

## Checked, and not

Checked locally: the migration on Postgres, the zip and folder pickers in the browser, detection of an uploaded
Node app, accepting a change, and `git clone`, shallow clone, fetch by commit and `fsck --strict` with real git.

Not checked: any deploy on a live Coolify (whether it clones this address and the pinned commit), and the bucket
against real Hetzner storage.

## Open

- **Coolify only.** Vercel and Railway build from a GitHub repository, so an upload is refused there.
- **The fetch address is a password that never changes.** Coolify's public source has nowhere to put another
  credential, so anyone with the address can read the code. It is stored encrypted and masked in DeployAt's logs,
  but Coolify shows it in its own UI and nothing rotates it.
- **No previews, push deploys or checks.** All three react to GitHub events.
- **Deleting a user leaves their files in the bucket.** The rows go with the user; the cleanup job finds uploads
  by row, so it never sees those files again.
