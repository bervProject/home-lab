import type { ApiErrorBody, AuthStatus } from './types';

export const CSRF_HEADER = 'X-CSRF-TOKEN';

export class ApiError extends Error {
  readonly status: number;
  readonly field: string | null;
  readonly retryAfterSeconds: number | null;

  constructor(status: number, message: string, field: string | null = null, retryAfterSeconds: number | null = null) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.field = field;
    this.retryAfterSeconds = retryAfterSeconds;
  }
}

type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

export interface ApiClientOptions {
  baseUrl?: string;
  fetchImpl?: FetchLike;
  /** Called when a request other than login/setup gets 401. */
  onUnauthorized?: () => void;
}

/** Typed JSON client for the backup manager REST API. Keeps the anti-forgery token and sends it on unsafe methods. */
export class ApiClient {
  private csrfToken: string | null = null;
  private readonly baseUrl: string;
  private readonly fetchImpl: FetchLike;
  onUnauthorized?: () => void;

  constructor(options: ApiClientOptions = {}) {
    this.baseUrl = options.baseUrl ?? '';
    this.fetchImpl = options.fetchImpl ?? ((input, init) => fetch(input, init));
    this.onUnauthorized = options.onUnauthorized;
  }

  get<T>(path: string, signal?: AbortSignal): Promise<T> {
    return this.request<T>('GET', path, undefined, signal);
  }
  post<T>(path: string, body?: unknown): Promise<T> {
    return this.request<T>('POST', path, body);
  }
  put<T>(path: string, body?: unknown): Promise<T> {
    return this.request<T>('PUT', path, body);
  }
  patch<T>(path: string, body?: unknown): Promise<T> {
    return this.request<T>('PATCH', path, body);
  }
  delete<T>(path: string): Promise<T> {
    return this.request<T>('DELETE', path);
  }

  // --- auth ---

  async authStatus(): Promise<AuthStatus> {
    return this.remember(await this.request<AuthStatus>('GET', '/api/auth/status'));
  }
  async setup(password: string): Promise<AuthStatus> {
    return this.remember(await this.request<AuthStatus>('POST', '/api/auth/setup', { password }));
  }
  async login(password: string): Promise<AuthStatus> {
    return this.remember(await this.request<AuthStatus>('POST', '/api/auth/login', { password }));
  }
  async logout(): Promise<void> {
    await this.request<void>('POST', '/api/auth/logout');
    this.csrfToken = null;
  }

  private remember(status: AuthStatus): AuthStatus {
    this.csrfToken = status.csrfToken;
    return status;
  }

  private async request<T>(method: string, path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    if (method !== 'GET' && this.csrfToken) headers[CSRF_HEADER] = this.csrfToken;

    const response = await this.fetchImpl(this.baseUrl + path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: 'same-origin',
      signal,
    });

    if (!response.ok) {
      const payload = (await readJson<ApiErrorBody>(response)) ?? {};
      if (response.status === 401 && !path.startsWith('/api/auth/')) this.onUnauthorized?.();
      throw new ApiError(
        response.status,
        payload.error ?? `Request failed (${response.status})`,
        payload.field ?? null,
        payload.retryAfterSeconds ?? null,
      );
    }
    if (response.status === 204) return undefined as T;
    return (await readJson<T>(response)) as T;
  }
}

async function readJson<T>(response: Response): Promise<T | null> {
  const text = await response.text();
  if (!text) return null;
  try {
    return JSON.parse(text) as T;
  } catch {
    return null;
  }
}

export const api = new ApiClient();
