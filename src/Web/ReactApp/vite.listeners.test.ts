import { afterEach, describe, expect, it, vi } from 'vitest';
import { Server, createServer as createNetServer, type AddressInfo } from 'node:net';
import { resolve } from 'node:path';
import { createServer, resolveConfig, type ViteDevServer } from 'vite';

const configFile = resolve(__dirname, 'vite.config.ts');
const loopbackAddresses = ['127.0.0.1', '::1'];

// Hold every probe open until all ports are chosen so they are distinct.
const freePorts = async (count: number) => {
  const probes = await Promise.all(
    Array.from({ length: count }, () =>
      new Promise<Server>((done, fail) => {
        const probe = createNetServer();
        probe.once('error', fail);
        probe.listen(0, '127.0.0.1', () => done(probe));
      })),
  );
  const ports = probes.map((probe) => (probe.address() as AddressInfo).port);
  await Promise.all(probes.map((probe) => new Promise((done) => probe.close(done))));
  return ports;
};

// Vite only logs listener errors, so surface them instead of waiting for a timeout.
const listening = (server: Server) =>
  server.listening
    ? Promise.resolve()
    : new Promise<void>((done, fail) => {
        server.once('listening', () => done());
        server.once('error', fail);
      });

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
    const [httpPort, hmrPort] = await freePorts(2);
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

  it('carries HMR on the HTTP listener for an IPv6 literal host', async () => {
    process.env.PRINTFARMER_DEV_HOST = '::1';
    const config = await resolveConfig({ configFile, logLevel: 'silent' }, 'serve');

    expect(config.server.ws && config.server.ws.host).toBeUndefined();
    expect(config.server.ws && config.server.ws.port).toBe(config.server.port);
    expect(config.server.strictPort).toBe(true);
  });

  it.each([
    ['PRINTFARMER_DEV_HOST=0.0.0.0', '0.0.0.0', undefined],
    ['PRINTFARMER_DEV_HOST=::0', '::0', undefined],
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
