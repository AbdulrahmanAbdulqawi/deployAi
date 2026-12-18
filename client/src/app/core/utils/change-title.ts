/**
 * What a change is called: the first line of its commit message. A merged pull request's first line is
 * "Merge pull request #12 from anna/flowers-2"; what the change was about is on the line below it.
 */
export function changeTitle(message: string | null | undefined): string | null {
  const lines = (message ?? '')
    .split('\n')
    .map(line => line.trim())
    .filter(line => line.length > 0);
  if (lines.length === 0) {
    return null;
  }
  return /^Merge pull request #\d+/.test(lines[0]) && lines[1] ? lines[1] : lines[0];
}
