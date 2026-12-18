import * as signalR from '@microsoft/signalr';
import { AuthService } from './auth.service';
import { SignalRService } from './signalr.service';

/** A connection that never leaves the page: it keeps what was registered so a test can play the server. */
class FakeConnection {
  state = signalR.HubConnectionState.Disconnected;
  readonly invoked: unknown[][] = [];
  private readonly listeners = new Map<string, (...args: unknown[]) => void>();
  private back: () => unknown = () => undefined;

  on(event: string, listener: (...args: unknown[]) => void): void {
    this.listeners.set(event, listener);
  }
  onreconnected(listener: () => unknown): void {
    this.back = listener;
  }
  async start(): Promise<void> {
    this.state = signalR.HubConnectionState.Connected;
  }
  async invoke(...args: unknown[]): Promise<void> {
    this.invoked.push(args);
  }
  say(event: string, ...args: unknown[]): void {
    this.listeners.get(event)?.(...args);
  }
  async dropAndReturn(): Promise<void> {
    await this.back();
  }
}

class TestService extends SignalRService {
  readonly fake = new FakeConnection();
  protected override build(): signalR.HubConnection {
    return this.fake as unknown as signalR.HubConnection;
  }
}

describe('SignalRService', () => {
  let service: TestService;

  beforeEach(() => {
    service = new TestService({ accessToken: 'made-up' } as AuthService);
  });

  // The connection outlives a page. A second publish in one visit was heard only by the first one's
  // handlers, which ignored it, so its page never moved.
  it('tells the newest listener, not the one that opened the connection', async () => {
    const first = jasmine.createSpy('first');
    const second = jasmine.createSpy('second');
    await service.connect({ onStatusChanged: first });
    await service.connect({ onStatusChanged: second });

    service.fake.say('StatusChanged', 'dep-2', 'coolify', 'success', 'target-1');

    expect(first).not.toHaveBeenCalled();
    expect(second).toHaveBeenCalledOnceWith('dep-2', 'coolify', 'success', 'target-1');
  });

  it('listens to the same publish again after the connection drops', async () => {
    await service.connect({});
    await service.joinDeployment('dep-1');

    await service.fake.dropAndReturn();

    expect(service.fake.invoked).toEqual([['JoinDeployment', 'dep-1'], ['JoinDeployment', 'dep-1']]);
  });

  it('does not go back to a publish the page has left', async () => {
    await service.connect({});
    await service.joinDeployment('dep-1');
    await service.leaveDeployment('dep-1');

    await service.fake.dropAndReturn();

    expect(service.fake.invoked).toEqual([['JoinDeployment', 'dep-1'], ['LeaveDeployment', 'dep-1']]);
  });
});
