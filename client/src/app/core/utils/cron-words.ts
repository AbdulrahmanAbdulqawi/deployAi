const Days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

const number = (field: string, max: number): number | null => {
  const value = /^\d{1,2}$/.test(field) ? Number(field) : NaN;
  return value <= max ? value : null;
};

/**
 * A cron schedule as somebody would say it, for the shapes people really write. Null for any other, so the
 * schedule itself is shown rather than a sentence that might be wrong.
 */
export function cronInWords(schedule: string | null | undefined): string | null {
  const parts = (schedule ?? '').trim().split(/\s+/);
  if (parts.length !== 5) {
    return null;
  }
  const [minute, hour, day, month, weekday] = parts;
  if (month !== '*') {
    return null;
  }

  const everyDay = day === '*' && weekday === '*';
  if (everyDay && hour === '*') {
    if (minute === '*' || minute === '*/1') {
      return 'every minute';
    }
    const step = /^\*\/(\d{1,2})$/.exec(minute);
    // */7 starts again at each hour, so "every 7 minutes" would be untrue.
    if (step && Number(step[1]) > 1 && 60 % Number(step[1]) === 0) {
      return `every ${Number(step[1])} minutes`;
    }
    return number(minute, 59) === 0 ? 'every hour' : null;
  }

  const m = number(minute, 59);
  const h = number(hour, 23);
  if (m === null || h === null) {
    return null;
  }
  const at = `at ${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}`;
  if (everyDay) {
    return `every day ${at}`;
  }
  if (day === '*' && weekday === '1-5') {
    return `Monday to Friday ${at}`;
  }
  const dayOfWeek = number(weekday, 7);
  if (day === '*' && dayOfWeek !== null) {
    return `every ${Days[dayOfWeek]} ${at}`;
  }
  const dayOfMonth = number(day, 31);
  return weekday === '*' && dayOfMonth ? `on day ${dayOfMonth} of every month ${at}` : null;
}
