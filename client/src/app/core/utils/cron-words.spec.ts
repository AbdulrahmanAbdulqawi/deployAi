import { cronInWords } from './cron-words';

describe('cronInWords', () => {
  const cases: [string, string][] = [
    ['* * * * *', 'every minute'],
    ['*/15 * * * *', 'every 15 minutes'],
    ['0 * * * *', 'every hour'],
    ['0 3 * * *', 'every day at 03:00'],
    ['30 18 * * *', 'every day at 18:30'],
    ['0 9 * * 1', 'every Monday at 09:00'],
    ['0 9 * * 7', 'every Sunday at 09:00'],
    ['0 9 * * 1-5', 'Monday to Friday at 09:00'],
    ['0 6 1 * *', 'on day 1 of every month at 06:00']
  ];
  for (const [schedule, words] of cases) {
    it(`says ${schedule} as "${words}"`, () => expect(cronInWords(schedule)).toBe(words));
  }

  // A sentence that is only nearly right is worse than the schedule itself.
  for (const schedule of ['*/7 * * * *', '5 * * * *', '0 3 * 6 *', '0 3 1 * 1', '0 9,17 * * *', '0 25 * * *', '@daily', '', null]) {
    it(`says nothing for ${schedule}, so the schedule is shown as it is`, () => expect(cronInWords(schedule)).toBeNull());
  }
});
