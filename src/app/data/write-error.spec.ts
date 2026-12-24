import { HttpErrorResponse } from '@angular/common/http';
import { describeWriteFailure } from './write-error';

const failure = (status: number) => new HttpErrorResponse({ status });

describe('describeWriteFailure', () => {
  it('tells a signed-out user to sign in', () => {
    expect(describeWriteFailure(failure(401), 'Could not save')).toBe('Sign in to make changes.');
  });

  it('says a refused write is not permitted', () => {
    expect(describeWriteFailure(failure(403), 'Could not save')).toContain('permission');
  });

  it('says the server rejected the values for a 400 and a 422', () => {
    expect(describeWriteFailure(failure(400), 'Could not save')).toContain('rejected');
    expect(describeWriteFailure(failure(422), 'Could not save')).toContain('rejected');
  });

  it('names the action and the status otherwise, and says when there was no response', () => {
    expect(describeWriteFailure(failure(500), 'Could not save')).toBe('Could not save (500).');
    expect(describeWriteFailure(failure(0), 'Could not save')).toBe('Could not save (no response).');
    expect(describeWriteFailure(new Error('x'), 'Could not save')).toBe('Could not save.');
  });
});
