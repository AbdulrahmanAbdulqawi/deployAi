import { describe, expect, it } from 'vitest';
import { filterRuntimeLogs } from './runtime-logs.js';

const output = [
  'info: Microsoft.Hosting.Lifetime[14] Now listening on: http://[::]:8080',
  'info: Request starting GET /api/v1/items',
  'fail: Microsoft.AspNetCore.Server.Kestrel[13] Unhandled exception while processing request',
  "      System.InvalidOperationException: The LINQ expression could not be translated.",
  '         at Microsoft.EntityFrameworkCore.Query.QueryableMethodTranslatingExpressionVisitor.Translate()',
  '         at Items.Api.ItemsController.Get()',
  'info: Request finished 500',
  '',
].join('\n');

describe('filterRuntimeLogs', () => {
  it('keeps the exception line and the stack frames under it, nothing else', () => {
    const result = filterRuntimeLogs(output, true);

    expect(result.logs.split('\n')).toEqual([
      'fail: Microsoft.AspNetCore.Server.Kestrel[13] Unhandled exception while processing request',
      "      System.InvalidOperationException: The LINQ expression could not be translated.",
      '         at Microsoft.EntityFrameworkCore.Query.QueryableMethodTranslatingExpressionVisitor.Translate()',
      '         at Items.Api.ItemsController.Get()',
    ]);
    expect(result).toMatchObject({ totalLines: 7, shownLines: 4, filter: 'problems' });
  });

  it('returns everything untouched without the filter', () => {
    expect(filterRuntimeLogs(output, false)).toMatchObject({ logs: output, shownLines: 7, filter: 'none' });
  });

  it('says plainly when nothing looked like a problem', () => {
    expect(filterRuntimeLogs('info: started\ninfo: ready\n', true)).toMatchObject({ shownLines: 0, logs: '' });
  });
});
