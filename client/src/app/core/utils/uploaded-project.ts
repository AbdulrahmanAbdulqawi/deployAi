/** The owner an uploaded project goes by where DeployAt expects `owner/repo`; no GitHub account can have it. */
const UploadOwner = '_uploads';

/** The upload behind an app's repository name, or null when the app's code is on GitHub. */
export function uploadIdOf(repositoryFullName: string | null | undefined): string | null {
  const [owner, id] = (repositoryFullName ?? '').split('/');
  return owner === UploadOwner && id ? id : null;
}
