import { afterEach, describe, expect, it, vi } from 'vitest';
import { Server, createServer as createNetServer, type AddressInfo } from 'node:net';
import { resolve } from 'node:path';
import { createServer, resolveConfig, type ViteDevServer } from 'vite';

const configFile = resolve(__dirname, 'vite.config.ts');
const loopbackAddresses = ['127.0.0.1', '::1'];

const freePort = () =>
  new Promise<number>((done, fail) => {
    const probe = createNetServer();
    probe.once('error', fail);
    probe.listen(0, '127.0.0.1', () => {
      const { port } = probe.address() as AddressInfo;
      probe.close(() => done(port));
    });
  });

const listening = (server: Server) =>
  server.listening ? Promise.resolve() : new Promise<void>((done) => server.once('listening', () => done()));

describe('dev server listener binding', () => {
  const originalDevHost = process.env.PRINTFARMER_DEV_HOST;
  let devServer: ViteDevServer | undefined;

  afterEach(async () => {
    vi.restoreAllMocks();
    await devServer?.close();
    devServer = undefined;
    if (originalDevHost === undefined) delete process.env.PRINTFARMER_DEV_HOST;
    else process.env.PRINTFARMER_DEV_HOST = originalDevHost;
  });

  it('binds both the HTTP and the separate HMR listener to loopback by default', async () => {
    delete process.env.PRINTFARMER_DEV_HOST;
    const [httpPort, hmrPort] = [await freePort(), await freePort()];
    const servers = new Map<number, Server>();
    const listen = Server.prototype.listen;
    vi.spyOn(Server.prototype, 'listen').mockImplementation(function (this: Server, ...args: unknown[]) {
      if (args[0] === httpPort || args[0] === hmrPort) servers.set(args[0] as number, this);
      return Reflect.apply(listen, this, args) as Server;
    });

    devServer = await createServer({
      configFile,
      logLevel: 'silent',
      optimizeDeps: { noDiscovery: true },
      server: { port: httpPort, strictPort: true, ws: { port: hmrPort } },
    });
    await devServer.listen();

    expect([...servers.keys()].sort()).toEqual([httpPort, hmrPort].sort());
    for (const server of servers.values()) {
      await listening(server);
      expect(loopbackAddresses).toContain((server.address() as AddressInfo).address);
    }
  }, 60_000);

  it('points browsers and the HMR listener at the configured host', async () => {
    delete process.env.PRINTFARMER_DEV_HOST;
    const loopback = await resolveConfig({ configFile, logLevel: 'silent' }, 'serve');
    expect(loopback.server.host).toBe('localhost');
    expect(loopback.server.ws && loopback.server.ws.host).toBe('localhost');

    process.env.PRINTFARMER_DEV_HOST = '192.0.2.10';
    const specific = await resolveConfig({ configFile, logLevel: 'silent' }, 'serve');
    expect(specific.server.ws && specific.server.ws.host).toBe('192.0.2.10');
  });

  it.each([
    ['PRINTFARMER_DEV_HOST=0.0.0.0', '0.0.0.0', undefined],
    ['CLI --host', undefined, true],
  ])('leaves the HMR host to the browser origin for a wildcard opt-in (%s)', async (_label, envHost, cliHost) => {
    if (envHost === undefined) delete process.env.PRINTFARMER_DEV_HOST;
    else process.env.PRINTFARMER_DEV_HOST = envHost;

    const config = await resolveConfig(
      { configFile, logLevel: 'silent', ...(cliHost === undefined ? {} : { server: { host: cliHost } }) },
      'serve',
    );

    expect(config.server.ws && config.server.ws.host).toBeUndefined();
  });
});
