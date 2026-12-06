import { DurableObject } from "cloudflare:workers";

export interface Env {
  SITE_ROOMS: DurableObjectNamespace<SiteRelayRoom>;
  RELAY_MASTER_SECRET?: string;
  /** Set to "false" in wrangler.toml [vars] to strictly forbid binary DO relay ($0 DO media traffic guarantee). */
  ALLOW_RELAY_FALLBACK?: string;
}

interface SocketAttachment {
  role: "agent" | "client";
  siteCode: string;
  authHash: string;
  sessionId: string;
  sessionNumericId: number;
  connectedAt: number;
}

interface SignalEnvelope {
  type: string;
  sessionId?: string;
  [key: string]: unknown;
}

const SITE_CODE_REGEX = /^[A-Za-z0-9_-]{3,48}$/;
const HEX64_REGEX = /^[a-f0-9]{64}$/;

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);

    if (url.pathname === "/" || url.pathname === "/health") {
      return Response.json({
        ok: true,
        service: "omniwatch-relay",
        protocol: "OmniTunnel/1.0",
        mode: "signaling+hibernation+e2ee-fallback",
      });
    }

    if (url.pathname !== "/ws" && url.pathname !== "/status") {
      return new Response("Not Found", { status: 404 });
    }

    const siteCode = (url.searchParams.get("site") ?? "").trim().toUpperCase();
    const authHash = (url.searchParams.get("token") ?? "").trim().toLowerCase();

    if (!SITE_CODE_REGEX.test(siteCode)) {
      return Response.json({ ok: false, error: "INVALID_SITE_CODE" }, { status: 400 });
    }
    if (!HEX64_REGEX.test(authHash)) {
      return Response.json({ ok: false, error: "INVALID_AUTH_HASH" }, { status: 401 });
    }

    if (env.RELAY_MASTER_SECRET) {
      const providedMaster = request.headers.get("X-OmniWatch-Master") ?? url.searchParams.get("master") ?? "";
      if (!timingSafeEqual(providedMaster, env.RELAY_MASTER_SECRET)) {
        return Response.json({ ok: false, error: "UNAUTHORIZED_MASTER" }, { status: 403 });
      }
    }

    const roomId = env.SITE_ROOMS.idFromName(siteCode);
    const stub = env.SITE_ROOMS.get(roomId);
    return stub.fetch(request);
  },
};

/**
 * One Durable Object instance per SiteCode.
 * Uses Cloudflare WebSocket Hibernation API so idle field agents consume ~0 compute duration.
 *
 * Normal operation (P2P Direct):
 *   1. Agent & Client exchange STUN public/LAN candidates + nonces over tiny JSON text frames.
 *   2. Both sides punch UDP directly and close/idle the WebSocket -> zero DO media traffic!
 *
 * Automatic Fallback (Strict Symmetric NAT / 4G):
 *   If UDP hole-punching times out (2.5s), encrypted binary frames prefixed with 4-byte uint32
 *   sessionNumericId are forwarded transparently (end-to-end AES-256-GCM encrypted; DO sees only ciphertext).
 */
export class SiteRelayRoom extends DurableObject<Env> {
  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    // Zero-wakeup keep-alive ping/pong while hibernated!
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"));
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);
    const siteCode = (url.searchParams.get("site") ?? "").trim().toUpperCase();
    const authHash = (url.searchParams.get("token") ?? "").trim().toLowerCase();

    if (url.pathname === "/status") {
      const agents = this.getSocketsByRole("agent").filter((s) => {
        const a = this.getAttachment(s);
        return a !== null && timingSafeEqual(a.authHash, authHash);
      });
      const clients = this.getSocketsByRole("client").filter((s) => {
        const a = this.getAttachment(s);
        return a !== null && timingSafeEqual(a.authHash, authHash);
      });
      return Response.json({
        ok: true,
        siteCode,
        agentOnline: agents.length > 0,
        agentCount: agents.length,
        clientCount: clients.length,
      });
    }

    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") {
      return new Response("Expected WebSocket Upgrade", { status: 426 });
    }

    const roleParam = (url.searchParams.get("role") ?? "").toLowerCase();
    if (roleParam !== "agent" && roleParam !== "client") {
      return Response.json({ ok: false, error: "INVALID_ROLE" }, { status: 400 });
    }

    const sessionId = (url.searchParams.get("session") ?? crypto.randomUUID().replace(/-/g, "").slice(0, 16)).trim();
    const sessionNumericId = parseInt(url.searchParams.get("sid") ?? "0", 10) >>> 0;

    if (roleParam === "client") {
      const activeAgents = this.getSocketsByRole("agent");
      if (activeAgents.length === 0) {
        return Response.json({ ok: false, error: "AGENT_OFFLINE", message: `案場 ${siteCode} 代理尚未上線` }, { status: 503 });
      }
      const matchedAgent = activeAgents.find((s) => {
        const a = this.getAttachment(s);
        return a !== null && timingSafeEqual(a.authHash, authHash);
      });
      if (!matchedAgent) {
        return Response.json({ ok: false, error: "AUTH_MISMATCH", message: "案場金鑰 (SiteSecret) 驗證失敗" }, { status: 403 });
      }
    } else {
      // Replace any stale agent sockets with the same siteCode so reconnects are instant
      for (const oldAgent of this.getSocketsByRole("agent")) {
        try {
          oldAgent.close(4001, "Replaced by newer agent connection");
        } catch {
          // ignore
        }
      }
    }

    const pair = new WebSocketPair();
    const [clientSocket, serverSocket] = Object.values(pair);

    const attachment: SocketAttachment = {
      role: roleParam,
      siteCode,
      authHash,
      sessionId,
      sessionNumericId,
      connectedAt: Date.now(),
    };

    const tags = [
      `role:${roleParam}`,
      `session:${sessionId}`,
      ...(sessionNumericId > 0 ? [`sid:${sessionNumericId}`] : []),
    ];
    this.ctx.acceptWebSocket(serverSocket, tags);
    serverSocket.serializeAttachment(attachment);

    // Send immediate welcome acknowledgement with observed edge client IP (helps diagnostics)
    const observedIp = request.headers.get("CF-Connecting-IP") ?? "";
    serverSocket.send(
      JSON.stringify({
        type: "welcome",
        role: roleParam,
        siteCode,
        sessionId,
        observedIp,
        agentOnline: roleParam === "agent" || this.getSocketsByRole("agent").length > 0,
      })
    );

    return new Response(null, { status: 101, webSocket: clientSocket });
  }

  async webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): Promise<void> {
    const sender = this.getAttachment(ws);
    if (!sender) return;

    // 1. Binary frame: End-to-End Encrypted Fallback Relay
    // Layout: [4-byte big-endian uint32 sessionNumericId][AES-256-GCM ciphertext]
    if (message instanceof ArrayBuffer) {
      if ((this.env.ALLOW_RELAY_FALLBACK ?? "false").toLowerCase() !== "true") {
        try {
          ws.send(JSON.stringify({ type: "error", code: "RELAY_DISABLED", message: "伺服器預設禁止 DO 備援中繼（僅允許 P2P 直連）" }));
        } catch { /* ignore */ }
        return;
      }
      if (message.byteLength < 5) return;
      const view = new DataView(message);
      const targetSid = view.getUint32(0, false);

      if (sender.role === "client") {
        const agent = this.findAuthorizedAgent(sender.authHash);
        if (agent) {
          try {
            agent.send(message);
          } catch {
            // ignore broken pipe
          }
        }
      } else {
        const client = this.findAuthorizedClientBySid(sender.authHash, targetSid);
        if (client) {
          try {
            client.send(message);
          } catch {
            // ignore
          }
        }
      }
      return;
    }

    // 2. Text frame: JSON Signaling (offer / answer / candidates / relay_mode / bye)
    let env: SignalEnvelope;
    try {
      env = JSON.parse(message) as SignalEnvelope;
    } catch {
      return;
    }

    if (env.type === "ping") {
      ws.send(JSON.stringify({ type: "pong", ts: Date.now() }));
      return;
    }

    if (sender.role === "client") {
      env.sessionId = sender.sessionId;
      env.sessionNumericId = sender.sessionNumericId;
      const agent = this.findAuthorizedAgent(sender.authHash);
      if (!agent) {
        ws.send(JSON.stringify({ type: "error", code: "AGENT_OFFLINE", message: "案場代理已離線" }));
        return;
      }
      try {
        agent.send(JSON.stringify(env));
      } catch {
        ws.send(JSON.stringify({ type: "error", code: "AGENT_SEND_FAILED" }));
      }
    } else {
      const targetSessionId = typeof env.sessionId === "string" ? env.sessionId : "";
      if (!targetSessionId) return;
      const client = this.findAuthorizedClientBySession(sender.authHash, targetSessionId);
      if (client) {
        try {
          client.send(JSON.stringify(env));
        } catch {
          // ignore
        }
      }
    }
  }

  async webSocketClose(ws: WebSocket): Promise<void> {
    const sender = this.getAttachment(ws);
    if (!sender) return;

    if (sender.role === "client") {
      const agent = this.findAuthorizedAgent(sender.authHash);
      if (agent) {
        try {
          agent.send(
            JSON.stringify({
              type: "client_disconnected",
              sessionId: sender.sessionId,
              sessionNumericId: sender.sessionNumericId,
            })
          );
        } catch {
          // ignore
        }
      }
    } else {
      // Notify connected clients that agent disconnected
      for (const client of this.getSocketsByRole("client")) {
        const a = this.getAttachment(client);
        if (a && timingSafeEqual(a.authHash, sender.authHash)) {
          try {
            client.send(JSON.stringify({ type: "agent_disconnected", siteCode: sender.siteCode }));
          } catch {
            // ignore
          }
        }
      }
    }
  }

  async webSocketError(ws: WebSocket): Promise<void> {
    await this.webSocketClose(ws);
  }

  private getSocketsByRole(role: "agent" | "client"): WebSocket[] {
    return this.ctx.getWebSockets(`role:${role}`);
  }

  private getAttachment(ws: WebSocket): SocketAttachment | null {
    try {
      return (ws.deserializeAttachment() as SocketAttachment | null) ?? null;
    } catch {
      return null;
    }
  }

  private findAuthorizedAgent(authHash: string): WebSocket | undefined {
    return this.getSocketsByRole("agent").find((s) => {
      const a = this.getAttachment(s);
      return a !== null && timingSafeEqual(a.authHash, authHash);
    });
  }

  private findAuthorizedClientBySession(authHash: string, sessionId: string): WebSocket | undefined {
    return this.ctx.getWebSockets(`session:${sessionId}`).find((s) => {
      const a = this.getAttachment(s);
      return a !== null && a.role === "client" && timingSafeEqual(a.authHash, authHash);
    });
  }

  private findAuthorizedClientBySid(authHash: string, sid: number): WebSocket | undefined {
    if (sid <= 0) return undefined;
    return this.ctx.getWebSockets(`sid:${sid}`).find((s) => {
      const a = this.getAttachment(s);
      return a !== null && a.role === "client" && timingSafeEqual(a.authHash, authHash);
    });
  }
}

function timingSafeEqual(a: string, b: string): boolean {
  const enc = new TextEncoder();
  const ba = enc.encode(a);
  const bb = enc.encode(b);
  if (ba.length !== bb.length) return false;
  let diff = 0;
  for (let i = 0; i < ba.length; i++) {
    diff |= ba[i] ^ bb[i];
  }
  return diff === 0;
}
