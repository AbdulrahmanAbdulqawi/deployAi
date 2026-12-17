/**
 * One answer to "is DeployAI itself working?", built from the API's three public health endpoints.
 *
 * Every part says ok, warning, failed or could_not_check. The last is not a softer failure: it means
 * nothing was learned (the API was down so the database could not be asked; a provider has no status
 * page DeployAI reads). Reporting it as ok would turn a blind check into a confident pass.
 */
export enum StatusLevel {
  Ok = 'ok',
  Warning = 'warning',
  Failed = 'failed',
  CouldNotCheck = 'could_not_check',
}

export interface StatusPart {
  status: StatusLevel;
  message: string;
  details?: Record<string, unknown>;
}

export interface PlatformStatus {
  overall: StatusLevel;
  apiUrl: string;
  api: StatusPart;
  database: StatusPart;
  providers: (StatusPart & { name: string })[];
}

/** What a public GET returned: an HTTP status and parsed JSON, or the network error that prevented one. */
export type ProbeResult =
  | { reached: true; httpStatus: number; body: unknown }
  | { reached: false; error: string };

export type Probe = (path: string) => Promise<ProbeResult>;

export async function readPlatformStatus(apiUrl: string, probe: Probe): Promise<PlatformStatus> {
  const health = await probe('/api/health');
  const api = apiPart(apiUrl, health);

  if (api.status !== StatusLevel.Ok) {
    const skipped: StatusPart = {
      status: StatusLevel.CouldNotCheck,
      message: 'Not asked: the API is not healthy, so its database cannot be asked through it.',
    };
    return { overall: api.status, apiUrl, api, database: skipped, providers: [] };
  }

  const [db, providers] = await Promise.all([probe('/api/health/db'), probe('/api/health/providers')]);
  const database = databasePart(db);
  const providerParts = providerPartsFrom(providers);

  // A provider DeployAI has no status source for (Railway, a self-hosted Coolify) is reported as
  // could_not_check on its own line, but does not colour the overall answer: otherwise "overall"
  // would never be ok, and an answer that is never ok is one people stop reading.
  const providerSignals = providerParts
    .map((p) => p.status)
    .filter((s) => s !== StatusLevel.CouldNotCheck);

  return {
    overall: worst([api.status, database.status, ...providerSignals]),
    apiUrl,
    api,
    database,
    providers: providerParts,
  };
}

function apiPart(apiUrl: string, result: ProbeResult): StatusPart {
  if (!result.reached) {
    return { status: StatusLevel.Failed, message: `The API at ${apiUrl} did not answer: ${result.error}` };
  }
  if (result.httpStatus === 200) {
    return { status: StatusLevel.Ok, message: 'The API is answering.' };
  }
  // A 404 here usually means something else owns the port (a container, another app), not that
  // DeployAI is broken: say so, because "DeployAI is down" sends people looking in the wrong place.
  const hint =
    result.httpStatus === 404
      ? ' Something is listening there, but it is probably not DeployAI — check DEPLOYAI_API_URL.'
      : '';
  return {
    status: StatusLevel.Failed,
    message: `${apiUrl} answered HTTP ${result.httpStatus} to /api/health.${hint}`,
  };
}

function databasePart(result: ProbeResult): StatusPart {
  if (!result.reached) {
    return { status: StatusLevel.CouldNotCheck, message: `Could not ask about the database: ${result.error}` };
  }

  const body = (result.body ?? {}) as {
    status?: string;
    message?: string;
    database?: string;
    pendingMigrations?: string[];
    migrationsApplied?: string[];
    tables?: Record<string, number>;
  };

  if (result.httpStatus === 503) {
    return { status: StatusLevel.Failed, message: body.message ?? 'The API cannot reach its database.' };
  }
  if (result.httpStatus !== 200 || body.status !== 'ok') {
    return {
      status: StatusLevel.CouldNotCheck,
      message: `Unexpected answer from /api/health/db (HTTP ${result.httpStatus}).`,
    };
  }

  const pending = body.pendingMigrations ?? [];
  const details = {
    database: body.database,
    migrationsApplied: body.migrationsApplied?.length ?? 0,
    pendingMigrations: pending,
    tables: body.tables,
  };

  // Pending migrations on a running API mean startup migration did not finish: the code expects a
  // schema the database does not have yet.
  return pending.length > 0
    ? {
        status: StatusLevel.Warning,
        message: `Connected, but ${pending.length} migration(s) are not applied: ${pending.join(', ')}.`,
        details,
      }
    : { status: StatusLevel.Ok, message: 'Connected; every migration applied.', details };
}

function providerPartsFrom(result: ProbeResult): (StatusPart & { name: string })[] {
  if (!result.reached || result.httpStatus !== 200) {
    return [
      {
        name: 'providers',
        status: StatusLevel.CouldNotCheck,
        message: result.reached
          ? `Unexpected answer from /api/health/providers (HTTP ${result.httpStatus}).`
          : `Could not ask about providers: ${result.error}`,
      },
    ];
  }

  const providers = ((result.body as { providers?: { name: string; status: string; message?: string | null }[] })
    ?.providers ?? []);

  return providers.map((p) => {
    const level =
      p.status === 'operational'
        ? StatusLevel.Ok
        : p.status === 'degraded'
          ? StatusLevel.Warning
          : p.status === 'incident'
            ? StatusLevel.Failed
            : StatusLevel.CouldNotCheck;

    // "self-hosted" (Coolify) and "unknown" (Railway, which DeployAI reads no status page for) are
    // not passes: nothing was asked.
    const message =
      level === StatusLevel.CouldNotCheck
        ? `${p.message ?? 'No status source.'} (reported "${p.status}"; not checked)`
        : (p.message ?? p.status);

    return { name: p.name, status: level, message };
  });
}

const SEVERITY: Record<StatusLevel, number> = {
  [StatusLevel.Ok]: 0,
  [StatusLevel.CouldNotCheck]: 1,
  [StatusLevel.Warning]: 2,
  [StatusLevel.Failed]: 3,
};

function worst(levels: StatusLevel[]): StatusLevel {
  return levels.reduce((a, b) => (SEVERITY[b] > SEVERITY[a] ? b : a), StatusLevel.Ok);
}
