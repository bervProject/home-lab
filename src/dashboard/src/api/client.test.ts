import { ApiClient, ApiError } from './client';

function make(responses: Response[]) {
  const calls: { url: string; init?: RequestInit }[] = [];
  const client = new ApiClient({
    fetchImpl: async (url, init) => {
      calls.push({ url, init });
      return responses.shift()!;
    },
  });
  return { client, calls };
}

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status });

describe('ApiClient', () => {
  it('sends the token from login on unsafe requests but not on GET', async () => {
    const { client, calls } = make([
      json(200, { setupRequired: false, authenticated: true, csrfToken: 'abc' }),
      json(200, { ok: true }),
      json(200, { ok: true }),
    ]);
    await client.login('pw');
    await client.post('/api/jobs/1/pause');
    await client.get('/api/jobs');
    expect((calls[1].init!.headers as Record<string, string>)['X-CSRF-TOKEN']).toBe('abc');
    expect((calls[2].init!.headers as Record<string, string>)['X-CSRF-TOKEN']).toBeUndefined();
  });

  it('throws ApiError with the server message and field', async () => {
    const { client } = make([json(400, { error: 'bad', field: 'root' })]);
    await expect(client.get('/api/rules')).rejects.toMatchObject({ status: 400, message: 'bad', field: 'root' });
  });

  it('reports 401 on normal calls but not on auth calls', async () => {
    const { client } = make([json(401, { error: 'x' }), json(401, { error: 'Invalid password.' })]);
    let count = 0;
    client.onUnauthorized = () => count++;
    await expect(client.get('/api/jobs')).rejects.toBeInstanceOf(ApiError);
    await expect(client.login('pw')).rejects.toBeInstanceOf(ApiError);
    expect(count).toBe(1);
  });

  it('returns undefined for 204', async () => {
    const { client } = make([new Response(null, { status: 204 })]);
    await expect(client.post('/api/x')).resolves.toBeUndefined();
  });
});
