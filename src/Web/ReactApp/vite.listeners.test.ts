import { afterEach, describe, expect, it, vi } from 'vitest';
import { get } from 'node:http';
import { Server, createServer as createNetServer, type AddressInfo } from 'node:net';
import { resolve } from 'node:path';
import { createServer, resolveConfig, type InlineConfig, type ViteDevServer } from 'vite';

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

const ipv6LoopbackAvailable = await new Promise<boolean>((done) => {
  const probe = createNetServer();
  probe.once('error', () => done(false));
  probe.listen(0, '::1', () => probe.close(() => done(true)));
});

// Vite also opens short-lived port probes that may already be closed, so give
// each captured server a bounded chance to start listening. Vite only logs
// listener errors other than its probes' EADDRINUSE; surface them.
const settled = (server: Server) =>
  server.listening
    ? Promise.resolve()
    : new Promise<void>((done, fail) => {
        const timer = setTimeout(done, 2_000);
        const finish = () => {
          clearTimeout(timer);
          done();
        };
        server.once('listening', finish);
        server.once('close', finish);
        server.once('error', (error: NodeJS.ErrnoException) => {
          clearTimeout(timer);
          if (error.code === 'EADDRINUSE') done();
          else fail(error);
        });
      });

// The HMR client Vite serves to browsers, with the host and port it will dial.
const viteClient = (host: string, port: number) =>
  new Promise<string>((done, fail) => {
    get({ host, port, path: '/@vite/client' }, (response) => {
      let body = '';
      response.setEncoding('utf8');
      response.on('data', (chunk: string) => (body += chunk));
      response.on('end', () => done(body));
    }).on('error', fail);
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

  // Starts the real config and returns every server Vite asked to listen.
  const startDevServer = async (server: InlineConfig['server']) => {
    const listeners: Server[] = [];
    const listen = Server.prototype.listen;
    vi.spyOn(Server.prototype, 'listen').mockImplementation(function (this: Server, ...args: unknown[]) {
      listeners.push(this);
      return Reflect.apply(listen, this, args) as Server;
    });
    devServer = await createServer({
      configFile,
      logLevel: 'silent',
      optimizeDeps: { noDiscovery: true },
      server: { strictPort: true, ...server },
    });
    await devServer.listen();
    await Promise.all(listeners.map(settled));
    return listeners.filter((listener) => listener.listening).map((listener) => listener.address() as AddressInfo);
  };

  it('binds both the HTTP and the separate HMR listener to loopback by default', async () => {
    delete process.env.PRINTFARMER_DEV_HOST;
    const [httpPort, hmrPort] = await freePorts(2);

    const bound = await startDevServer({ port: httpPort, ws: { port: hmrPort } });

    expect(bound.map(({ port }) => port).sort()).toEqual([httpPort, hmrPort].sort());
    for (const { address } of bound) expect(loopbackAddresses).toContain(address);
    const client = await viteClient('localhost', httpPort);
    expect(client).toContain(`const hmrPort = ${hmrPort};`);
    expect(client).toContain('"localhost" || importMetaUrl.hostname');
  }, 60_000);

  it.skipIf(!ipv6LoopbackAvailable)(
    'serves HMR on the actual HTTP listener for an IPv6 literal host, even on an ephemeral port',
    async () => {
      process.env.PRINTFARMER_DEV_HOST = '::1';

      const bound = await startDevServer({ port: 0 });

      expect(bound).toHaveLength(1);
      expect(bound[0].address).toBe('::1');
      const client = await viteClient('::1', bound[0].port);
      expect(client).toContain('const hmrPort = null;');
      expect(client).toContain('null || importMetaUrl.hostname');
    },
    60_000,
  );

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