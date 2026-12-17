/**
 * Lines worth a first look in a container's output: errors, exceptions, fatal exits and stack
 * frames that follow them. Matches the shapes RuntimeExceptionCheck reads on the server side
 * (.NET "Unhandled exception", Node/Next "Error:" and "at ..." frames, Python tracebacks), loosely —
 * this is a filter for reading, not a verdict.
 */
const PROBLEM = /\b(error|exception|fatal|panic|unhandled|traceback|crit(ical)?|failed)\b|\w(Exception|Error)\b/i;
const FRAME = /^\s+(at\s|File\s"|---\s)/;

export interface FilteredLogs {
  totalLines: number;
  shownLines: number;
  filter: 'none' | 'problems';
  logs: string;
}

export function filterRuntimeLogs(raw: string, problemsOnly: boolean): FilteredLogs {
  const lines = raw.split(/\r?\n/);
  const total = lines.length && lines[lines.length - 1] === '' ? lines.length - 1 : lines.length;

  if (!problemsOnly) {
    return { totalLines: total, shownLines: total, filter: 'none', logs: raw };
  }

  const kept: string[] = [];
  let inTrace = false;
  for (const line of lines) {
    if (PROBLEM.test(line)) {
      kept.push(line);
      inTrace = true;
    } else if (inTrace && FRAME.test(line)) {
      kept.push(line);
    } else {
      inTrace = false;
    }
  }

  return { totalLines: total, shownLines: kept.length, filter: 'problems', logs: kept.join('\n') };
}
