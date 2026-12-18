import { Injectable } from '@angular/core';
import * as signalR from '@microsoft/signalr';
import { API_BASE_URL } from '../api-base';
import { AuthService } from './auth.service';
import { ReleaseFailureReason } from '../models/api.models';

/** The failure analysis the API broadcasts as `FailureAnalysisReady`. */
export interface LiveFailureAnalysis {
  category: string;
  /** Why the release did not go live; null when the analysis has none. */
  reason?: ReleaseFailureReason | null;
  summary: string;
  errorExcerpt?: string;
  referencedFiles: string[];
  canRequestClaudeFix: boolean;
}

/** `targetId` says which part an update is about; an API older than the page leaves it out. */
export interface DeploymentEventHandlers {
  onLogLine?: (deploymentId: string, providerName: string, sequence: number, line: string, targetId?: string) => void;
  onStatusChanged?: (deploymentId: string, providerName: string, status: string, targetId?: string) => void;
  onCompleted?: (deploymentId: string, finalStatus: string) => void;
  onFailureAnalysisReady?: (
    deploymentId: string,
    targetId: string,
    providerName: string,
    analysis: LiveFailureAnalysis
  ) => void;
}

@Injectable({ providedIn: 'root' })
export class SignalRService {
  private connection: signalR.HubConnection | null = null;
  // Read on every event rather than captured when the connection opened: the connection outlives a page,
  // so a second publish in the same visit was listened to by the first one's handlers, which ignored it.
  private handlers: DeploymentEventHandlers = {};
  private joined: string | null = null;

  constructor(private readonly auth: AuthService) {}

  async connect(handlers: DeploymentEventHandlers): Promise<void> {
    this.handlers = handlers;
    if (this.connection?.state === signalR.HubConnectionState.Connected) {
      return;
    }

    this.connection = this.build();

    this.connection.on('LogLine', (deploymentId: string, providerName: string, sequence: number, line: string, targetId?: string) => {
      this.handlers.onLogLine?.(deploymentId, providerName, sequence, line, targetId);
    });

    this.connection.on('StatusChanged', (deploymentId: string, providerName: string, status: string, targetId?: string) => {
      this.handlers.onStatusChanged?.(deploymentId, providerName, status, targetId);
    });

    this.connection.on('DeploymentCompleted', (deploymentId: string, finalStatus: string) => {
      this.handlers.onCompleted?.(deploymentId, finalStatus);
    });

    this.connection.on(
      'FailureAnalysisReady',
      (
        deploymentId: string,
        targetId: string,
        providerName: string,
        analysis: LiveFailureAnalysis
      ) => {
        this.handlers.onFailureAnalysisReady?.(deploymentId, targetId, providerName, analysis);
      }
    );

    // The server forgets who was listening when a connection drops, so coming back means joining again.
    this.connection.onreconnected(async () => {
      if (this.joined) {
        await this.joinDeployment(this.joined);
      }
    });

    await this.connection.start();
  }

  protected build(): signalR.HubConnection {
    return new signalR.HubConnectionBuilder()
      .withUrl(`${API_BASE_URL}/hubs/deployments`, {
        accessTokenFactory: () => this.auth.accessToken ?? ''
      })
      .withAutomaticReconnect()
      .build();
  }

  async joinDeployment(deploymentId: string): Promise<void> {
    this.joined = deploymentId;
    if (this.connection?.state === signalR.HubConnectionState.Connected) {
      await this.connection.invoke('JoinDeployment', deploymentId);
    }
  }

  async leaveDeployment(deploymentId: string): Promise<void> {
    if (this.joined === deploymentId) {
      this.joined = null;
    }
    if (this.connection?.state === signalR.HubConnectionState.Connected) {
      await this.connection.invoke('LeaveDeployment', deploymentId);
    }
  }

  async disconnect(): Promise<void> {
    if (this.connection) {
      await this.connection.stop();
      this.connection = null;
    }
  }
}
