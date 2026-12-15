import type { BrowserContext, Page, WebSocketRoute } from '@playwright/test';

/** In-process SignalR fixture; never connects the intercepted socket to a server. */
export async function installPrintersHub(target: BrowserContext | Page) {
  let socket: WebSocketRoute | undefined;
  await target.routeWebSocket(/\/hubs\/printers(?:\?|$)/, route => {
    route.onMessage(message => {
      for (const record of String(message).split('\u001e').filter(Boolean)) {
        const frame = JSON.parse(record);
        if (frame.protocol === 'json') {
          route.send('{}\u001e');
          socket = route;
        } else if (frame.type === 1 && frame.invocationId) {
          route.send(`${JSON.stringify({ type: 3, invocationId: frame.invocationId })}\u001e`);
        }
      }
    });
  });
  return {
    isConnected: () => socket !== undefined,
    async disconnect() {
      if (!socket) throw new Error('The printers hub has not connected yet.');
      const previous = socket;
      socket = undefined;
      await previous.close({ code: 1012, reason: 'Simulated service restart' });
    },
    emit(event: string, payload: unknown) {
      if (!socket) throw new Error('The printers hub has not connected yet.');
      socket.send(`${JSON.stringify({ type: 1, target: event, arguments: [payload] })}\u001e`);
    },
  };
}
