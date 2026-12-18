import { DeploymentStatus } from '../models/api.models';

/** What the last publish means for the person looking at the app. */
export enum PublishState {
  New = 'new',
  Live = 'live',
  Working = 'working',
  Failed = 'failed',
  NeedsYou = 'needs-you',
  Quiet = 'quiet'
}

export function publishState(status: string | undefined): PublishState {
  switch (status) {
    case undefined:
      return PublishState.New;
    case DeploymentStatus.Success:
      return PublishState.Live;
    case DeploymentStatus.Pending:
    case DeploymentStatus.InProgress:
      return PublishState.Working;
    case DeploymentStatus.Failed:
      return PublishState.Failed;
    case DeploymentStatus.Partial:
    case DeploymentStatus.WaitingForYou:
    case DeploymentStatus.NeedsSettings:
      return PublishState.NeedsYou;
    default:
      return PublishState.Quiet;
  }
}

/**
 * What happened last, in a sentence. The app card said "Updated 3h ago" for every finished publish,
 * failed ones included, which told people a change was out when it was not.
 */
export function publishStory(status: string | undefined, completedAt: string | undefined): string {
  const when = timeAgo(completedAt);
  switch (publishState(status)) {
    case PublishState.New:
      return 'Not published yet.';
    case PublishState.Live:
      return when ? `Published ${when}.` : 'Published.';
    case PublishState.Working:
      return 'Publishing now. It can take a few minutes.';
    case PublishState.Failed:
      return when ? `The last try, ${when}, did not work.` : 'The last try did not work.';
    case PublishState.NeedsYou:
      return status === DeploymentStatus.NeedsSettings
        ? 'It needs a setting from you before it can run.'
        : status === DeploymentStatus.Partial
          ? 'Part of the last publish did not work.'
          : 'It is waiting for something only you can do.';
    default:
      return status === DeploymentStatus.Cancelled ? 'The last publish was stopped.' : 'The last change had nothing new to publish.';
  }
}

/** How one publish ended, in a word or two. Null for a status this page has never heard of. */
export function publishWord(status: string | undefined): string | null {
  switch (status) {
    case DeploymentStatus.Success:
      return 'Went live';
    case DeploymentStatus.InProgress:
      return 'Publishing';
    case DeploymentStatus.Pending:
      return 'Starting';
    case DeploymentStatus.Failed:
      return 'Failed';
    case DeploymentStatus.Partial:
      return 'Partly live';
    case DeploymentStatus.Cancelled:
      return 'Stopped';
    case DeploymentStatus.Skipped:
      return 'Nothing new';
    case DeploymentStatus.WaitingForYou:
      return 'Waiting for you';
    case DeploymentStatus.NeedsSettings:
      return 'Needs settings';
    default:
      return null;
  }
}

/** What pressing Publish would be from here. Null while one is running: pressing again only queues the same work. */
export function publishLabel(state: PublishState): string | null {
  switch (state) {
    case PublishState.Working:
      return null;
    case PublishState.New:
      return 'Publish';
    case PublishState.Failed:
    case PublishState.NeedsYou:
      return 'Try again';
    default:
      return 'Publish again';
  }
}

/** The button that leads to the latest publish; null when there is nothing there worth a visit. */
export function lastPublishLabel(state: PublishState, canFix = false): string | null {
  switch (state) {
    case PublishState.Working:
      return 'Watch it';
    case PublishState.Failed:
      return canFix ? 'Fix it' : 'See what happened';
    case PublishState.NeedsYou:
      return 'See what it needs';
    default:
      return null;
  }
}

/** "3 hours ago", or "on 4 March 2026" once that says more. Null when there is no time to tell. */
export function timeAgo(value: string | null | undefined): string | null {
  if (!value) {
    return null;
  }
  const seconds = Math.round((Date.now() - new Date(value).getTime()) / 1000);
  if (seconds < 60) {
    return 'just now';
  }
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) {
    return ago(minutes, 'minute');
  }
  const hours = Math.round(minutes / 60);
  if (hours < 24) {
    return ago(hours, 'hour');
  }
  const days = Math.round(hours / 24);
  return days < 30 ? ago(days, 'day') : `on ${longDate(value)}`;
}

/** "4 March 2026" in the reader's own language. Digits alone (4/3) mean two different days to two readers. */
export function longDate(value: string): string {
  return new Date(value).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' });
}

function ago(count: number, unit: string): string {
  return `${count} ${unit}${count === 1 ? '' : 's'} ago`;
}
