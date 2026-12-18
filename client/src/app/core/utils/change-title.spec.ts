import { changeTitle } from './change-title';

describe('changeTitle', () => {
  it('is the first line of the message', () => {
    expect(changeTitle('Add the spring bouquets\n\nCo-Authored-By: someone')).toBe('Add the spring bouquets');
  });

  it('names a merged pull request by what it changed, not by its number', () => {
    expect(changeTitle('Merge pull request #12 from anna/flowers-2\n\nDelivery days')).toBe('Delivery days');
    expect(changeTitle('Merge pull request #12 from anna/flowers-2')).toBe('Merge pull request #12 from anna/flowers-2');
  });

  it('is nothing when there is no message', () => {
    expect(changeTitle(null)).toBeNull();
    expect(changeTitle(' \n ')).toBeNull();
  });
});
