const SESSION_COOKIE = "antizin_session";
const STATE_COOKIE = "discord_oauth_state";
const APP_NEXT_COOKIE = "antizin_app_next";
const SESSION_TTL_SECONDS = 60 * 60 * 24 * 30; // 30 days
const APP_TOKEN_TTL_SECONDS = 60 * 60 * 24 * 90; // 90 days
const MAX_UPLOAD_BYTES = 95 * 1024 * 1024; // stay safely under 100 MB Worker body limit

const ALLOWED_VIDEO_EXTENSIONS = new Set([
  "mp4",
  "webm",
  "mov",
  "mkv",
  "m4v",
  "avi",
]);

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === "/auth/login" && request.method === "GET") {
      return handleLogin(url, env);
    }

    if (url.pathname === "/auth/callback" && request.method === "GET") {
      return handleCallback(request, url, env);
    }

    if (url.pathname === "/auth/logout" && request.method === "POST") {
      return handleLogout(url);
    }

    if (url.pathname === "/auth/app-login" && request.method === "GET") {
      return handleAppLogin(request, url, env);
    }

    if (url.pathname === "/auth/app-authorize" && request.method === "POST") {
      return handleAppAuthorize(request, env);
    }

    if (url.pathname === "/api/me" && request.method === "GET") {
      return handleMe(request, env);
    }

    if (url.pathname === "/api/clips" && request.method === "GET") {
      return handleListClips(request, env);
    }

    if (url.pathname === "/api/clips" && request.method === "POST") {
      return handleUploadClip(request, url, env);
    }

    const shareMatch = url.pathname.match(/^\/api\/clips\/([a-zA-Z0-9-]+)\/(share|unshare)$/);
    if (shareMatch && request.method === "POST") {
      return handleSetClipVisibility(request, url, env, shareMatch[1], shareMatch[2] === "share");
    }

    const videoMatch = url.pathname.match(/^\/api\/clips\/([a-zA-Z0-9-]+)\/video$/);
    if (videoMatch && (request.method === "GET" || request.method === "HEAD")) {
      return handleGetClipVideo(request, env, videoMatch[1], false);
    }

    const thumbMatch = url.pathname.match(/^\/api\/clips\/([a-zA-Z0-9-]+)\/thumbnail$/);
    if (thumbMatch && request.method === "GET") {
      return handleGetClipThumbnail(request, env, thumbMatch[1]);
    }

    const publicVideoMatch = url.pathname.match(/^\/c\/([a-zA-Z0-9-]+)\/video$/);
    if (publicVideoMatch && (request.method === "GET" || request.method === "HEAD")) {
      return handleGetClipVideo(request, env, publicVideoMatch[1], true);
    }

    const oembedMatch = url.pathname.match(/^\/c\/([a-zA-Z0-9-]+)\/oembed\.json$/);
    if (oembedMatch && request.method === "GET") {
      return handlePublicClipOEmbed(url, env, oembedMatch[1]);
    }

    const publicPageMatch = url.pathname.match(/^\/c\/([a-zA-Z0-9-]+)$/);
    if (publicPageMatch && request.method === "GET") {
      return handlePublicClipPage(url, env, publicPageMatch[1]);
    }

    const clipMatch = url.pathname.match(/^\/api\/clips\/([a-zA-Z0-9-]+)$/);
    if (clipMatch && request.method === "DELETE") {
      return handleDeleteClip(request, env, clipMatch[1]);
    }

    if (url.pathname === "/app/latest.json" && request.method === "GET") {
      return handleReleaseAsset(env, "releases/latest.json", "application/json; charset=utf-8", null, "no-cache");
    }

    if (
      (url.pathname === "/download" ||
        url.pathname === "/app/67Clipping-Setup.exe" ||
        url.pathname === "/app/AntizinClips-Setup.exe") &&
      (request.method === "GET" || request.method === "HEAD")
    ) {
      return handleReleaseAsset(
        env,
        "releases/67Clipping-Setup.exe",
        "application/vnd.microsoft.portable-executable",
        "67Clipping-Setup.exe",
        "public, max-age=300",
        request.method === "HEAD"
      );
    }

    if (
      (url.pathname === "/app/67Clipping.exe" || url.pathname === "/app/AntizinClips.exe") &&
      (request.method === "GET" || request.method === "HEAD")
    ) {
      return handleReleaseAsset(
        env,
        "releases/67Clipping.exe",
        "application/vnd.microsoft.portable-executable",
        "67Clipping.exe",
        "public, max-age=300",
        request.method === "HEAD"
      );
    }

    if (url.pathname === "/" && request.method === "GET") {
      return new Response(INDEX_HTML, {
        headers: {
          "content-type": "text/html; charset=utf-8",
          "cache-control": "no-store",
        },
      });
    }

    return new Response("Not Found", { status: 404 });
  },
};

function handleLogin(url, env) {
  if (!env.DISCORD_CLIENT_ID) {
    return new Response("Missing DISCORD_CLIENT_ID secret.", { status: 500 });
  }

  const state = randomHex(16);
  const redirectUri = `${url.origin}/auth/callback`;

  const authUrl = new URL("https://discord.com/oauth2/authorize");
  authUrl.searchParams.set("client_id", env.DISCORD_CLIENT_ID);
  authUrl.searchParams.set("redirect_uri", redirectUri);
  authUrl.searchParams.set("response_type", "code");
  authUrl.searchParams.set("scope", "identify");
  authUrl.searchParams.set("state", state);

  const headers = new Headers();
  headers.set("location", authUrl.toString());
  headers.append(
    "set-cookie",
    buildCookie(STATE_COOKIE, state, {
      maxAge: 600,
      secure: url.protocol === "https:",
    })
  );

  return new Response(null, { status: 302, headers });
}

async function handleCallback(request, url, env) {
  if (!env.DISCORD_CLIENT_ID || !env.DISCORD_CLIENT_SECRET || !env.SESSION_SECRET) {
    return new Response("Worker auth secrets are not configured.", { status: 500 });
  }

  const error = url.searchParams.get("error");
  if (error) {
    return new Response(`Discord login cancelled or failed: ${error}`, { status: 400 });
  }

  const code = url.searchParams.get("code");
  const state = url.searchParams.get("state");
  const cookies = parseCookies(request.headers.get("cookie") || "");

  if (!code || !state || !cookies[STATE_COOKIE] || cookies[STATE_COOKIE] !== state) {
    return new Response("Invalid OAuth state.", { status: 400 });
  }

  const redirectUri = `${url.origin}/auth/callback`;
  const tokenRes = await fetch("https://discord.com/api/oauth2/token", {
    method: "POST",
    headers: { "content-type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      client_id: env.DISCORD_CLIENT_ID,
      client_secret: env.DISCORD_CLIENT_SECRET,
      grant_type: "authorization_code",
      code,
      redirect_uri: redirectUri,
    }),
  });

  if (!tokenRes.ok) {
    return new Response("Failed to exchange Discord OAuth code.", { status: 502 });
  }

  const tokenData = await tokenRes.json();
  const userRes = await fetch("https://discord.com/api/users/@me", {
    headers: { authorization: `Bearer ${tokenData.access_token}` },
  });

  if (!userRes.ok) {
    return new Response("Failed to fetch Discord user profile.", { status: 502 });
  }

  const discordUser = await userRes.json();
  const now = new Date().toISOString();
  let siteId = null;

  if (env.DB) {
    const saved = await env.DB.prepare(
      `INSERT INTO users (id, username, global_name, avatar, created_at, last_login_at)
       VALUES (?, ?, ?, ?, ?, ?)
       ON CONFLICT(id) DO UPDATE SET
         username = excluded.username,
         global_name = excluded.global_name,
         avatar = excluded.avatar,
         last_login_at = excluded.last_login_at
       RETURNING site_id`
    )
      .bind(
        discordUser.id,
        discordUser.username,
        discordUser.global_name || null,
        discordUser.avatar || null,
        now,
        now
      )
      .first();

    if (saved) {
      siteId = saved.site_id;
    }
  }

  const sessionToken = await signSession(
    {
      site_id: siteId,
      id: discordUser.id,
      username: discordUser.username,
      global_name: discordUser.global_name || null,
      avatar: discordUser.avatar || null,
      exp: Math.floor(Date.now() / 1000) + SESSION_TTL_SECONDS,
    },
    env.SESSION_SECRET
  );

  let redirectAfterLogin = "/";
  if (cookies[APP_NEXT_COOKIE]) {
    const parsed = parseAppNext(cookies[APP_NEXT_COOKIE]);
    if (parsed) {
      redirectAfterLogin = `/auth/app-login?port=${parsed.port}&state=${encodeURIComponent(parsed.state)}`;
    }
  }

  const headers = new Headers();
  headers.set("location", redirectAfterLogin);
  headers.append(
    "set-cookie",
    buildCookie(STATE_COOKIE, "", { maxAge: 0, secure: url.protocol === "https:" })
  );
  if (cookies[APP_NEXT_COOKIE]) {
    headers.append(
      "set-cookie",
      buildCookie(APP_NEXT_COOKIE, "", { maxAge: 0, secure: url.protocol === "https:" })
    );
  }
  headers.append(
    "set-cookie",
    buildCookie(SESSION_COOKIE, sessionToken, {
      maxAge: SESSION_TTL_SECONDS,
      secure: url.protocol === "https:",
    })
  );

  return new Response(null, { status: 302, headers });
}

function parseAppNext(raw) {
  if (!raw || typeof raw !== "string") return null;
  const idx = raw.indexOf(":");
  if (idx <= 0) return null;
  const port = Number(raw.slice(0, idx));
  const state = raw.slice(idx + 1);
  if (!Number.isInteger(port) || port < 1024 || port > 65535) return null;
  if (!/^[a-zA-Z0-9_-]{8,128}$/.test(state)) return null;
  return { port, state };
}

async function handleAppLogin(request, url, env) {
  const port = Number(url.searchParams.get("port"));
  const state = url.searchParams.get("state") || "";
  if (!Number.isInteger(port) || port < 1024 || port > 65535 || !/^[a-zA-Z0-9_-]{8,128}$/.test(state)) {
    return new Response("Invalid desktop login parameters.", { status: 400 });
  }

  const session = await getCookieSession(request, env);
  if (!session) {
    const headers = new Headers();
    headers.set("location", "/auth/login");
    headers.append(
      "set-cookie",
      buildCookie(APP_NEXT_COOKIE, `${port}:${state}`, {
        maxAge: 600,
        secure: url.protocol === "https:",
      })
    );
    return new Response(null, { status: 302, headers });
  }

  const name = escapeHtml(session.global_name || session.username || "Discord user");
  const html = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Authorize 67 Clipping</title>
  <style>
    body { margin: 0; min-height: 100vh; display: grid; place-items: center; font-family: system-ui, -apple-system, sans-serif; background: #0f0f10; color: #eee; padding: 24px; }
    .box { max-width: 380px; width: 100%; background: #161619; border: 1px solid #2b2b30; border-radius: 10px; padding: 22px; text-align: center; }
    button { font: inherit; padding: 10px 18px; border-radius: 6px; border: 1px solid #5865F2; background: #5865F2; color: #fff; cursor: pointer; width: 100%; margin-top: 12px; }
    .meta { color: #aaa; font-size: 14px; margin-top: 8px; }
  </style>
</head>
<body>
  <div class="box">
    <div style="font-weight:600;font-size:17px;">Connect 67 Clipping App</div>
    <div class="meta">Signed in as <strong>${name}</strong></div>
    <form method="POST" action="/auth/app-authorize">
      <input type="hidden" name="port" value="${port}" />
      <input type="hidden" name="state" value="${escapeHtml(state)}" />
      <button type="submit">Authorize Desktop App</button>
    </form>
  </div>
</body>
</html>`;

  return new Response(html, {
    headers: { "content-type": "text/html; charset=utf-8", "cache-control": "no-store" },
  });
}

async function handleAppAuthorize(request, env) {
  if (!env.SESSION_SECRET) {
    return new Response("Worker auth secrets are not configured.", { status: 500 });
  }

  const session = await getCookieSession(request, env);
  if (!session) {
    return new Response("Please sign in first.", { status: 401 });
  }

  const form = await request.formData();
  const port = Number(form.get("port"));
  const state = String(form.get("state") || "");
  if (!Number.isInteger(port) || port < 1024 || port > 65535 || !/^[a-zA-Z0-9_-]{8,128}$/.test(state)) {
    return new Response("Invalid desktop authorization parameters.", { status: 400 });
  }

  let siteId = session.site_id ?? null;
  if (env.DB && siteId == null) {
    const row = await env.DB.prepare("SELECT site_id FROM users WHERE id = ?")
      .bind(session.id)
      .first();
    if (row) siteId = row.site_id;
  }

  const appToken = await signSession(
    {
      site_id: siteId,
      id: session.id,
      username: session.username,
      global_name: session.global_name || null,
      avatar: session.avatar || null,
      token_type: "app",
      exp: Math.floor(Date.now() / 1000) + APP_TOKEN_TTL_SECONDS,
    },
    env.SESSION_SECRET
  );

  const callbackUrl = `http://127.0.0.1:${port}/callback?token=${encodeURIComponent(appToken)}&state=${encodeURIComponent(state)}`;
  return Response.redirect(callbackUrl, 303);
}

function handleLogout(url) {
  const headers = new Headers({ "content-type": "application/json" });
  headers.append(
    "set-cookie",
    buildCookie(SESSION_COOKIE, "", { maxAge: 0, secure: url.protocol === "https:" })
  );
  return new Response(JSON.stringify({ ok: true }), { status: 200, headers });
}

async function getCookieSession(request, env) {
  if (!env.SESSION_SECRET) return null;
  const cookies = parseCookies(request.headers.get("cookie") || "");
  const token = cookies[SESSION_COOKIE];
  if (!token) return null;
  return verifySession(token, env.SESSION_SECRET);
}

async function getSession(request, env) {
  if (!env.SESSION_SECRET) return null;
  const auth = request.headers.get("authorization") || "";
  if (auth.startsWith("Bearer ")) {
    const bearer = auth.slice(7).trim();
    if (bearer) {
      return verifySession(bearer, env.SESSION_SECRET);
    }
  }
  return getCookieSession(request, env);
}

async function handleMe(request, env) {
  const session = await getSession(request, env);
  if (!session) {
    return json({ user: null }, 401);
  }

  if (env.DB) {
    const row = await env.DB.prepare(
      "SELECT site_id, id, username, global_name, avatar, created_at, last_login_at FROM users WHERE id = ?"
    )
      .bind(session.id)
      .first();

    if (row) {
      return json({ user: row }, 200);
    }
  }

  return json(
    {
      user: {
        site_id: session.site_id ?? null,
        id: session.id,
        username: session.username,
        global_name: session.global_name,
        avatar: session.avatar,
      },
    },
    200
  );
}

async function handleListClips(request, env) {
  const session = await getSession(request, env);
  if (!session) {
    return json({ error: "Unauthorized" }, 401);
  }
  if (!env.DB) {
    return json({ error: "Database not configured" }, 503);
  }

  const { results } = await env.DB.prepare(
    `SELECT id, user_site_id, user_id, title, content_type, size_bytes, is_public, width, height, duration_seconds, created_at
     FROM clips
     WHERE user_id = ?
     ORDER BY created_at DESC
     LIMIT 100`
  )
    .bind(session.id)
    .all();

  const origin = new URL(request.url).origin;
  const clips = (results || []).map((c) => ({
    ...c,
    share_url: c.is_public ? `${origin}/c/${c.id}` : null,
  }));

  return json({ clips }, 200);
}

async function handleUploadClip(request, url, env) {
  const session = await getSession(request, env);
  if (!session) {
    return json({ error: "Unauthorized" }, 401);
  }
  if (!env.DB || !hasClipStorage(env)) {
    return json({ error: "Clip storage is not configured yet." }, 503);
  }

  let formData;
  try {
    formData = await request.formData();
  } catch (err) {
    return json({ error: `Expected multipart/form-data upload (${err?.message || "parse error"}).` }, 400);
  }

  const file = formData.get("file");
  if (!file || typeof file === "string") {
    return json({ error: "Missing video file." }, 400);
  }

  if (file.size <= 0) {
    return json({ error: "File is empty." }, 400);
  }

  if (file.size > MAX_UPLOAD_BYTES) {
    return json({ error: "File exceeds 95 MB upload limit." }, 413);
  }

  const ext = getFileExtension(file.name);
  const isVideoMime = typeof file.type === "string" && file.type.startsWith("video/");
  if (!isVideoMime && !ALLOWED_VIDEO_EXTENSIONS.has(ext)) {
    return json({ error: "Only video files are allowed." }, 400);
  }

  const rawTitle = formData.get("title");
  const title =
    (typeof rawTitle === "string" ? rawTitle.trim() : "") ||
    (file.name ? file.name.replace(/\.[^/.]+$/, "") : "") ||
    "Untitled Clip";
  const safeTitle = title.slice(0, 120);

  const rawPublic = formData.get("is_public");
  const isPublic = rawPublic === "1" || rawPublic === "true" ? 1 : 0;
  const width = parseOptionalInt(formData.get("width"));
  const height = parseOptionalInt(formData.get("height"));
  const durationSeconds = parseOptionalNumber(formData.get("duration_seconds"));

  const clipId = crypto.randomUUID();
  const safeExt = ALLOWED_VIDEO_EXTENSIONS.has(ext) ? ext : "mp4";
  const r2Key = `clips/${session.id}/${clipId}.${safeExt}`;
  const contentType = isVideoMime ? file.type : `video/${safeExt === "mov" ? "quicktime" : safeExt}`;
  const rawCreatedAt = formData.get("created_at");
  const parsedCreatedMs = typeof rawCreatedAt === "string" ? Date.parse(rawCreatedAt) : NaN;
  const createdAt = Number.isFinite(parsedCreatedMs)
    ? new Date(parsedCreatedMs).toISOString()
    : new Date().toISOString();
  const rawTakenTz = formData.get("taken_tz");
  const takenTz =
    typeof rawTakenTz === "string" && rawTakenTz.trim().length > 0 && rawTakenTz.trim().length <= 64
      ? rawTakenTz.trim()
      : null;

  let userSiteId = session.site_id ?? null;
  if (userSiteId == null) {
    const userRow = await env.DB.prepare("SELECT site_id FROM users WHERE id = ?")
      .bind(session.id)
      .first();
    if (userRow) userSiteId = userRow.site_id;
  }

  try {
    await storagePut(env, r2Key, file.stream(), file.size, contentType);
  } catch {
    return json({ error: "Failed to upload clip to storage." }, 502);
  }

  const thumbFile = formData.get("thumbnail");
  if (thumbFile && typeof thumbFile !== "string" && thumbFile.size > 0 && thumbFile.size <= 2 * 1024 * 1024) {
    const thumbKey = `thumbs/${session.id}/${clipId}.jpg`;
    await storagePut(env, thumbKey, thumbFile.stream(), thumbFile.size, "image/jpeg").catch(() => {});
  }

  try {
    await env.DB.prepare(
      `INSERT INTO clips (id, user_site_id, user_id, title, r2_key, content_type, size_bytes, is_public, width, height, duration_seconds, created_at, taken_tz)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
    )
      .bind(
        clipId,
        userSiteId,
        session.id,
        safeTitle,
        r2Key,
        contentType,
        file.size,
        isPublic,
        width,
        height,
        durationSeconds,
        createdAt,
        takenTz
      )
      .run();
  } catch (err) {
    await storageDelete(env, r2Key).catch(() => {});
    return json({ error: "Failed to save clip metadata." }, 500);
  }

  return json(
    {
      clip: {
        id: clipId,
        user_site_id: userSiteId,
        user_id: session.id,
        title: safeTitle,
        content_type: contentType,
        size_bytes: file.size,
        is_public: isPublic,
        width,
        height,
        duration_seconds: durationSeconds,
        share_url: isPublic ? `${url.origin}/c/${clipId}` : null,
        created_at: createdAt,
      },
    },
    201
  );
}

async function handleSetClipVisibility(request, url, env, clipId, makePublic) {
  const session = await getSession(request, env);
  if (!session) {
    return json({ error: "Unauthorized" }, 401);
  }
  if (!env.DB) {
    return json({ error: "Database not configured." }, 503);
  }

  const nextVal = makePublic ? 1 : 0;
  const updated = await env.DB.prepare(
    "UPDATE clips SET is_public = ? WHERE id = ? AND user_id = ? RETURNING id, is_public"
  )
    .bind(nextVal, clipId, session.id)
    .first();

  if (!updated) {
    return json({ error: "Not Found" }, 404);
  }

  return json(
    {
      ok: true,
      id: updated.id,
      is_public: updated.is_public,
      share_url: updated.is_public ? `${url.origin}/c/${updated.id}` : null,
    },
    200
  );
}

function formatClipTimestamp(createdAtIso, takenTz) {
  const d = new Date(createdAtIso);
  if (Number.isNaN(d.getTime())) return createdAtIso || "";
  const opts = {
    month: "short",
    day: "numeric",
    year: "numeric",
    hour: "numeric",
    minute: "2-digit",
    hour12: true,
    timeZoneName: "short",
  };
  if (takenTz) {
    try {
      return new Intl.DateTimeFormat("en-US", { ...opts, timeZone: takenTz }).format(d);
    } catch {
      // Fall back to UTC for invalid timezone strings
    }
  }
  return new Intl.DateTimeFormat("en-US", { ...opts, timeZone: "UTC" }).format(d);
}

async function loadPublicClipEmbedData(url, env, clipId) {
  if (!env.DB) return { error: new Response("Database not configured.", { status: 503 }) };

  const clip = await env.DB.prepare(
    `SELECT c.id, c.title, c.content_type, c.size_bytes, c.width, c.height, c.created_at, c.taken_tz,
            u.username, u.global_name, u.avatar, u.id AS discord_id
     FROM clips c
     LEFT JOIN users u ON u.id = c.user_id
     WHERE c.id = ? AND c.is_public = 1`
  )
    .bind(clipId)
    .first();

  if (!clip) return { error: new Response("Clip not found.", { status: 404 }) };

  const author = clip.global_name || clip.username || "User";
  return {
    clip,
    author,
    siteHeader: `antizin.xyz | ${author}`,
    takenAtText: formatClipTimestamp(clip.created_at, clip.taken_tz),
    pageUrl: `${url.origin}/c/${clip.id}`,
    videoUrl: `${url.origin}/c/${clip.id}/video`,
    oembedUrl: `${url.origin}/c/${clip.id}/oembed.json`,
    width: clip.width || 1920,
    height: clip.height || 1080,
    contentType: clip.content_type || "video/mp4",
  };
}

async function handlePublicClipOEmbed(url, env, clipId) {
  const data = await loadPublicClipEmbedData(url, env, clipId);
  if (data.error) return data.error;

  const payload = {
    version: "1.0",
    type: "video",
    provider_name: data.siteHeader,
    provider_url: url.origin,
    author_name: data.takenAtText,
    title: data.clip.title,
    width: data.width,
    height: data.height,
    html: `<video src="${escapeHtml(data.videoUrl)}" controls></video>`,
  };

  return new Response(JSON.stringify(payload), {
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "public, max-age=60",
    },
  });
}

async function handlePublicClipPage(url, env, clipId) {
  const data = await loadPublicClipEmbedData(url, env, clipId);
  if (data.error) return data.error;

  const { clip, siteHeader, takenAtText, pageUrl, videoUrl, oembedUrl, width, height, contentType } = data;

  const html = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>${escapeHtml(clip.title)} - 67 Clipping</title>
  <meta property="og:type" content="video.other" />
  <meta property="og:site_name" content="${escapeHtml(siteHeader)}" />
  <meta property="og:title" content="${escapeHtml(clip.title)}" />
  <meta property="og:description" content="${escapeHtml(takenAtText)}" />
  <meta property="og:url" content="${escapeHtml(pageUrl)}" />
  <meta property="og:video" content="${escapeHtml(videoUrl)}" />
  <meta property="og:video:url" content="${escapeHtml(videoUrl)}" />
  <meta property="og:video:secure_url" content="${escapeHtml(videoUrl)}" />
  <meta property="og:video:type" content="${escapeHtml(contentType)}" />
  <meta property="og:video:width" content="${width}" />
  <meta property="og:video:height" content="${height}" />
  <meta name="twitter:card" content="player" />
  <meta name="twitter:title" content="${escapeHtml(clip.title)}" />
  <meta name="twitter:description" content="${escapeHtml(takenAtText)}" />
  <meta name="twitter:player" content="${escapeHtml(pageUrl)}" />
  <meta name="twitter:player:stream" content="${escapeHtml(videoUrl)}" />
  <meta name="twitter:player:stream:content_type" content="${escapeHtml(contentType)}" />
  <meta name="twitter:player:width" content="${width}" />
  <meta name="twitter:player:height" content="${height}" />
  <link rel="alternate" type="application/json+oembed" href="${escapeHtml(oembedUrl)}" title="${escapeHtml(clip.title)}" />
  <style>
    body { margin: 0; min-height: 100vh; display: grid; place-items: center; font-family: system-ui, -apple-system, sans-serif; background: #0f0f10; color: #eee; padding: 24px; box-sizing: border-box; }
    .wrap { width: 100%; max-width: 900px; }
    .site { color: #b5b5c0; font-size: 13px; font-weight: 600; margin-bottom: 3px; }
    .meta { color: #8b8b95; font-size: 13px; margin-bottom: 6px; }
    .title { font-size: 18px; font-weight: 600; margin-bottom: 14px; }
    video { width: 100%; max-height: 75vh; border-radius: 8px; background: #000; border: 1px solid #26262b; }
  </style>
</head>
<body>
  <div class="wrap">
    <div class="site">${escapeHtml(siteHeader)}</div>
    <div class="meta">${escapeHtml(takenAtText)}</div>
    <div class="title">${escapeHtml(clip.title)}</div>
    <video controls autoplay playsinline preload="metadata" src="${escapeHtml(videoUrl)}"></video>
  </div>
</body>
</html>`;

  return new Response(html, {
    headers: { "content-type": "text/html; charset=utf-8", "cache-control": "public, max-age=60" },
  });
}

async function handleGetClipVideo(request, env, clipId, publicOnly) {
  if (!env.DB || !hasClipStorage(env)) {
    return new Response("Clip storage is not configured.", { status: 503 });
  }

  let clip;
  if (publicOnly) {
    clip = await env.DB.prepare(
      "SELECT id, r2_key, content_type, size_bytes FROM clips WHERE id = ? AND is_public = 1"
    )
      .bind(clipId)
      .first();
  } else {
    const session = await getSession(request, env);
    if (!session) {
      return new Response("Unauthorized", { status: 401 });
    }
    clip = await env.DB.prepare(
      "SELECT id, r2_key, content_type, size_bytes FROM clips WHERE id = ? AND user_id = ?"
    )
      .bind(clipId, session.id)
      .first();
  }

  if (!clip) {
    return new Response("Not Found", { status: 404 });
  }

  const rangeHeader = request.headers.get("range");
  const parsedRange = parseByteRange(rangeHeader, clip.size_bytes);

  if (rangeHeader && !parsedRange) {
    return new Response("Range Not Satisfiable", {
      status: 416,
      headers: { "content-range": `bytes */${clip.size_bytes}` },
    });
  }

  const headers = new Headers();
  headers.set("content-type", clip.content_type || "video/mp4");
  headers.set("accept-ranges", "bytes");
  headers.set("cache-control", publicOnly ? "public, max-age=3600" : "private, max-age=3600");

  if (request.method === "HEAD") {
    if (parsedRange) {
      const length = parsedRange.end - parsedRange.start + 1;
      headers.set("content-range", `bytes ${parsedRange.start}-${parsedRange.end}/${clip.size_bytes}`);
      headers.set("content-length", String(length));
      return new Response(null, { status: 206, headers });
    }
    headers.set("content-length", String(clip.size_bytes));
    return new Response(null, { status: 200, headers });
  }

  const object = await storageGet(env, clip.r2_key, parsedRange);

  if (!object) {
    return new Response("Clip file missing from storage.", { status: 404 });
  }

  if (parsedRange) {
    const length = parsedRange.end - parsedRange.start + 1;
    headers.set("content-range", `bytes ${parsedRange.start}-${parsedRange.end}/${clip.size_bytes}`);
    headers.set("content-length", String(length));
    return new Response(object.body, { status: 206, headers });
  }

  headers.set("content-length", String(clip.size_bytes));
  return new Response(object.body, { status: 200, headers });
}

async function handleGetClipThumbnail(request, env, clipId) {
  const session = await getSession(request, env);
  if (!session) {
    return new Response("Unauthorized", { status: 401 });
  }
  if (!env.DB || !hasClipStorage(env)) {
    return new Response("Clip storage is not configured.", { status: 503 });
  }

  const clip = await env.DB.prepare(
    "SELECT id FROM clips WHERE id = ? AND user_id = ?"
  )
    .bind(clipId, session.id)
    .first();

  if (!clip) {
    return new Response("Not Found", { status: 404 });
  }

  const thumbKey = `thumbs/${session.id}/${clipId}.jpg`;
  const object = await storageGet(env, thumbKey, null);
  if (!object) {
    return new Response("Not Found", { status: 404 });
  }

  return new Response(object.body, {
    status: 200,
    headers: {
      "content-type": "image/jpeg",
      "cache-control": "private, max-age=3600",
    },
  });
}

async function handleDeleteClip(request, env, clipId) {
  const session = await getSession(request, env);
  if (!session) {
    return json({ error: "Unauthorized" }, 401);
  }
  if (!env.DB || !hasClipStorage(env)) {
    return json({ error: "Clip storage is not configured." }, 503);
  }

  const clip = await env.DB.prepare(
    "SELECT id, r2_key FROM clips WHERE id = ? AND user_id = ?"
  )
    .bind(clipId, session.id)
    .first();

  if (!clip) {
    return json({ error: "Not Found" }, 404);
  }

  await env.DB.prepare("DELETE FROM clips WHERE id = ? AND user_id = ?")
    .bind(clipId, session.id)
    .run();
  await storageDelete(env, clip.r2_key);
  await storageDelete(env, `thumbs/${session.id}/${clipId}.jpg`).catch(() => {});

  return json({ ok: true }, 200);
}

async function handleReleaseAsset(env, key, contentType, downloadName, cacheControl, headOnly = false) {
  if (!env.CLIPS_BUCKET) {
    return new Response("Release storage not configured.", { status: 503 });
  }

  const obj = headOnly ? await env.CLIPS_BUCKET.head(key) : await env.CLIPS_BUCKET.get(key);
  if (!obj) {
    return new Response("Release asset not found.", { status: 404 });
  }

  const headers = new Headers();
  headers.set("content-type", contentType);
  headers.set("cache-control", cacheControl);
  if (typeof obj.size === "number") {
    headers.set("content-length", String(obj.size));
  }
  if (downloadName) {
    headers.set("content-disposition", `attachment; filename="${downloadName}"`);
  }

  return new Response(headOnly ? null : obj.body, { status: 200, headers });
}

function isS3Configured(env) {
  return Boolean(
    env.S3_ENDPOINT &&
      env.S3_REGION &&
      env.S3_BUCKET &&
      env.S3_ACCESS_KEY_ID &&
      env.S3_SECRET_ACCESS_KEY
  );
}

function hasClipStorage(env) {
  return Boolean(isS3Configured(env) || env.CLIPS_BUCKET);
}

async function storagePut(env, key, stream, sizeBytes, contentType) {
  if (isS3Configured(env)) {
    const res = await s3Request(env, "PUT", key, {
      body: stream,
      extraHeaders: {
        "content-type": contentType,
        "content-length": String(sizeBytes),
      },
    });
    if (!res.ok) {
      throw new Error(`S3 PUT failed: ${res.status}`);
    }
    return;
  }
  await env.CLIPS_BUCKET.put(key, stream, {
    httpMetadata: { contentType },
  });
}

async function storageGet(env, key, parsedRange) {
  if (isS3Configured(env)) {
    const extraHeaders = parsedRange
      ? { range: `bytes=${parsedRange.start}-${parsedRange.end}` }
      : {};
    const res = await s3Request(env, "GET", key, { extraHeaders });
    if (res.status === 404) return null;
    if (!res.ok && res.status !== 206) {
      throw new Error(`S3 GET failed: ${res.status}`);
    }
    return { body: res.body };
  }

  const object = parsedRange
    ? await env.CLIPS_BUCKET.get(key, {
        range: { offset: parsedRange.start, length: parsedRange.end - parsedRange.start + 1 },
      })
    : await env.CLIPS_BUCKET.get(key);
  return object ? { body: object.body } : null;
}

async function storageDelete(env, key) {
  if (isS3Configured(env)) {
    const res = await s3Request(env, "DELETE", key);
    if (!res.ok && res.status !== 404) {
      throw new Error(`S3 DELETE failed: ${res.status}`);
    }
    return;
  }
  await env.CLIPS_BUCKET.delete(key);
}

async function s3Request(env, method, key, { body, extraHeaders = {} } = {}) {
  const endpoint = env.S3_ENDPOINT.replace(/\/+$/, "");
  const encodedBucket = awsUriEncode(env.S3_BUCKET);
  const encodedKey = key.split("/").map(awsUriEncode).join("/");
  const url = new URL(`${endpoint}/${encodedBucket}/${encodedKey}`);

  const amzDate = new Date().toISOString().replace(/[:-]|\.\d{3}/g, "");
  const dateStamp = amzDate.slice(0, 8);
  const payloadHash = "UNSIGNED-PAYLOAD";

  const canonicalHeaders =
    `host:${url.host}\n` +
    `x-amz-content-sha256:${payloadHash}\n` +
    `x-amz-date:${amzDate}\n`;
  const signedHeaders = "host;x-amz-content-sha256;x-amz-date";

  const canonicalRequest = [
    method,
    url.pathname,
    "",
    canonicalHeaders,
    signedHeaders,
    payloadHash,
  ].join("\n");

  const credentialScope = `${dateStamp}/${env.S3_REGION}/s3/aws4_request`;
  const stringToSign = [
    "AWS4-HMAC-SHA256",
    amzDate,
    credentialScope,
    await sha256Hex(canonicalRequest),
  ].join("\n");

  const kDate = await hmacSha256(new TextEncoder().encode(`AWS4${env.S3_SECRET_ACCESS_KEY}`), dateStamp);
  const kRegion = await hmacSha256(kDate, env.S3_REGION);
  const kService = await hmacSha256(kRegion, "s3");
  const kSigning = await hmacSha256(kService, "aws4_request");
  const signature = toHex(await hmacSha256(kSigning, stringToSign));

  const headers = new Headers(extraHeaders);
  headers.set("x-amz-date", amzDate);
  headers.set("x-amz-content-sha256", payloadHash);
  headers.set(
    "authorization",
    `AWS4-HMAC-SHA256 Credential=${env.S3_ACCESS_KEY_ID}/${credentialScope}, SignedHeaders=${signedHeaders}, Signature=${signature}`
  );

  return fetch(url.toString(), { method, headers, body });
}

function awsUriEncode(str) {
  return encodeURIComponent(str).replace(
    /[!'()*]/g,
    (c) => "%" + c.charCodeAt(0).toString(16).toUpperCase()
  );
}

function toHex(bytes) {
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

async function sha256Hex(text) {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return toHex(new Uint8Array(digest));
}

async function hmacSha256(keyBytes, message) {
  const key = await crypto.subtle.importKey(
    "raw",
    keyBytes,
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"]
  );
  const sig = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(message));
  return new Uint8Array(sig);
}

function escapeHtml(str) {
  return String(str ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function parseOptionalInt(val) {
  if (val == null || val === "") return null;
  const n = Number(val);
  return Number.isInteger(n) && n > 0 ? n : null;
}

function parseOptionalNumber(val) {
  if (val == null || val === "") return null;
  const n = Number(val);
  return Number.isFinite(n) && n > 0 ? n : null;
}

function getFileExtension(name) {
  if (!name || typeof name !== "string") return "";
  const idx = name.lastIndexOf(".");
  if (idx === -1) return "";
  return name.slice(idx + 1).toLowerCase();
}

function parseByteRange(header, totalSize) {
  if (!header || totalSize <= 0) return null;
  const match = header.match(/^bytes=(\d*)-(\d*)$/);
  if (!match) return null;

  const [, startStr, endStr] = match;
  if (!startStr && !endStr) return null;

  let start;
  let end;

  if (!startStr) {
    const suffixLength = Number(endStr);
    if (!Number.isFinite(suffixLength) || suffixLength <= 0) return null;
    start = Math.max(0, totalSize - suffixLength);
    end = totalSize - 1;
  } else {
    start = Number(startStr);
    end = endStr ? Number(endStr) : totalSize - 1;
  }

  if (!Number.isFinite(start) || !Number.isFinite(end)) return null;
  if (start < 0 || start >= totalSize || end < start) return null;
  end = Math.min(end, totalSize - 1);

  return { start, end };
}

function json(data, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
    },
  });
}

function parseCookies(header) {
  const out = {};
  for (const part of header.split(";")) {
    const idx = part.indexOf("=");
    if (idx === -1) continue;
    const key = part.slice(0, idx).trim();
    const val = part.slice(idx + 1).trim();
    if (key) out[key] = decodeURIComponent(val);
  }
  return out;
}

function buildCookie(name, value, { maxAge, secure }) {
  const attrs = [
    `${name}=${encodeURIComponent(value)}`,
    "Path=/",
    "HttpOnly",
    "SameSite=Lax",
    `Max-Age=${maxAge}`,
  ];
  if (secure) attrs.push("Secure");
  return attrs.join("; ");
}

function randomHex(byteLength) {
  const bytes = new Uint8Array(byteLength);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

async function getHmacKey(secret) {
  return crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(secret),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign", "verify"]
  );
}

function toBase64Url(bytes) {
  let binary = "";
  for (const b of bytes) binary += String.fromCharCode(b);
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function fromBase64Url(str) {
  const padded = str.replace(/-/g, "+").replace(/_/g, "/") + "===".slice((str.length + 3) % 4);
  const binary = atob(padded);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

async function signSession(payload, secret) {
  const body = toBase64Url(new TextEncoder().encode(JSON.stringify(payload)));
  const key = await getHmacKey(secret);
  const sig = new Uint8Array(await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(body)));
  return `${body}.${toBase64Url(sig)}`;
}

async function verifySession(token, secret) {
  const parts = token.split(".");
  if (parts.length !== 2) return null;
  const [body, sigB64] = parts;
  const key = await getHmacKey(secret);
  const valid = await crypto.subtle.verify(
    "HMAC",
    key,
    fromBase64Url(sigB64),
    new TextEncoder().encode(body)
  );
  if (!valid) return null;
  try {
    const payload = JSON.parse(new TextDecoder().decode(fromBase64Url(body)));
    if (!payload.exp || payload.exp < Math.floor(Date.now() / 1000)) return null;
    return payload;
  } catch {
    return null;
  }
}

const INDEX_HTML = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>67 Clipping</title>
  <style>
    * {
      box-sizing: border-box;
    }
    body {
      margin: 0;
      min-height: 100vh;
      display: grid;
      place-items: center;
      font-family: system-ui, -apple-system, sans-serif;
      background: #0f0f10;
      color: #eee;
      padding: 24px;
    }
    body.logged-in {
      display: block;
      padding: 0;
    }
    button, a.btn, input[type="text"] {
      font: inherit;
      padding: 10px 16px;
      border-radius: 6px;
      border: 1px solid #333;
      background: #222;
      color: #fff;
      text-decoration: none;
      display: inline-block;
    }
    button, a.btn {
      cursor: pointer;
    }
    a.discord {
      background: #5865F2;
      border-color: #5865F2;
    }
    button.danger {
      background: #3a1919;
      border-color: #6b2b2b;
      padding: 6px 12px;
      font-size: 13px;
    }
    .center-wrap {
      text-align: center;
    }
    .user-menu {
      position: fixed;
      top: 18px;
      right: 24px;
      z-index: 100;
    }
    .avatar-btn {
      padding: 0;
      width: 48px;
      height: 48px;
      border-radius: 50%;
      border: 2px solid #2f2f35;
      background: #1d1d20;
      overflow: hidden;
      display: flex;
      align-items: center;
      justify-content: center;
    }
    .avatar-btn:hover {
      border-color: #5865F2;
    }
    .avatar-btn img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
    }
    .dropdown {
      display: none;
      position: absolute;
      right: 0;
      top: calc(100% + 10px);
      width: 245px;
      background: #18181b;
      border: 1px solid #2b2b30;
      border-radius: 10px;
      padding: 14px;
      box-shadow: 0 12px 32px rgba(0, 0, 0, 0.55);
      text-align: left;
      z-index: 100;
    }
    .dropdown.open {
      display: block;
    }
    .dropdown-name {
      font-weight: 600;
      font-size: 15px;
      color: #fff;
      word-break: break-word;
    }
    .dropdown-handle {
      color: #8b8b95;
      font-size: 13px;
      margin-top: 2px;
    }
    .dropdown-ids {
      margin-top: 10px;
      padding-top: 10px;
      border-top: 1px solid #27272c;
      font-size: 13px;
      color: #b4b4bd;
      display: grid;
      gap: 4px;
    }
    .dropdown-actions {
      margin-top: 12px;
      padding-top: 12px;
      border-top: 1px solid #27272c;
    }
    .logout-btn {
      width: 100%;
      text-align: center;
      padding: 8px 12px;
      font-size: 14px;
      background: #242429;
      border-color: #35353c;
    }
    .logout-btn:hover {
      background: #2d2d34;
    }
    .container {
      width: 100%;
      max-width: 1080px;
      margin: 0 auto;
      padding: 76px 24px 48px;
    }
    .meta {
      margin: 6px 0;
      color: #9a9aa6;
      font-size: 13px;
    }
    .box {
      padding: 16px;
      border: 1px solid #26262b;
      border-radius: 10px;
      background: #141419;
      text-align: left;
    }
    .row {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
      align-items: center;
    }
    .row input[type="text"] {
      flex: 1;
      min-width: 180px;
      background: #101012;
    }
    .clips-head {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin: 24px 0 14px;
    }
    .clips {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(270px, 1fr));
      gap: 20px 16px;
    }
    .clip {
      text-align: left;
    }
    .thumb-wrap {
      position: relative;
      width: 100%;
      aspect-ratio: 16 / 9;
      border-radius: 8px;
      overflow: hidden;
      background: #060608;
      border: 1px solid #22222b;
      cursor: pointer;
    }
    .thumb-wrap:hover {
      border-color: #5865F2;
    }
    .thumb-wrap img,
    .thumb-wrap video {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
      pointer-events: none;
    }
    .badge {
      position: absolute;
      top: 8px;
      left: 8px;
      padding: 3px 7px;
      border-radius: 5px;
      font-size: 11px;
      font-weight: 600;
      background: rgba(29, 59, 94, 0.85);
      color: #bae6fd;
    }
    .badge.shared {
      background: rgba(60, 72, 168, 0.88);
      color: #e4e8ff;
    }
    .dur-pill {
      position: absolute;
      right: 8px;
      bottom: 8px;
      padding: 2px 6px;
      border-radius: 4px;
      font-size: 11px;
      font-weight: 600;
      background: rgba(11, 11, 14, 0.84);
      color: #fff;
    }
    .play-overlay {
      position: absolute;
      inset: 0;
      display: grid;
      place-items: center;
      background: rgba(0, 0, 0, 0.18);
      opacity: 0;
      transition: opacity 0.15s ease;
    }
    .thumb-wrap:hover .play-overlay {
      opacity: 1;
    }
    .play-circle {
      width: 44px;
      height: 44px;
      border-radius: 50%;
      display: grid;
      place-items: center;
      background: rgba(13, 13, 16, 0.78);
      border: 1px solid rgba(255, 255, 255, 0.35);
      color: #fff;
      font-size: 15px;
      padding-left: 2px;
    }
    .clip-title {
      margin-top: 8px;
      font-weight: 600;
      font-size: 14px;
      color: #f4f4f6;
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }
    .clip-sub {
      margin: 3px 0 8px;
      color: #858592;
      font-size: 12px;
    }
    .clip-btn {
      padding: 5px 10px;
      font-size: 12px;
    }
    .clip-btn.share {
      background: #5865F2;
      border-color: #5865F2;
    }
    dialog.player-modal {
      width: min(880px, 94vw);
      background: #141419;
      color: #eee;
      border: 1px solid #292935;
      border-radius: 12px;
      padding: 16px;
    }
    dialog.player-modal::backdrop {
      background: rgba(8, 8, 10, 0.82);
    }
    .player-head {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      margin-bottom: 12px;
    }
    .player-video {
      width: 100%;
      max-height: 70vh;
      border-radius: 8px;
      background: #000;
      display: block;
    }
  </style>
</head>
<body>
  <div id="app" class="center-wrap">Loading...</div>

  <script>
    const app = document.getElementById("app");
    let activeMenu = null;

    document.addEventListener("click", (e) => {
      if (activeMenu && !activeMenu.contains(e.target)) {
        const dd = activeMenu.querySelector(".dropdown");
        const btn = activeMenu.querySelector(".avatar-btn");
        if (dd) dd.classList.remove("open");
        if (btn) btn.setAttribute("aria-expanded", "false");
      }
    });

    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && activeMenu) {
        const dd = activeMenu.querySelector(".dropdown");
        const btn = activeMenu.querySelector(".avatar-btn");
        if (dd) dd.classList.remove("open");
        if (btn) btn.setAttribute("aria-expanded", "false");
      }
    });

    function getAvatarUrl(user) {
      if (user.avatar) {
        return \`https://cdn.discordapp.com/avatars/\${user.id}/\${user.avatar}.png?size=128\`;
      }
      const idx = Number((BigInt(user.id) >> 22n) % 6n);
      return \`https://cdn.discordapp.com/embed/avatars/\${idx}.png\`;
    }

    async function init() {
      const res = await fetch("/api/me");
      if (!res.ok) {
        renderLoggedOut();
        return;
      }
      const data = await res.json();
      if (!data.user) {
        renderLoggedOut();
        return;
      }
      renderLoggedIn(data.user);
    }

    function renderLoggedOut() {
      activeMenu = null;
      document.body.classList.remove("logged-in");
      app.className = "center-wrap";
      app.innerHTML = "";
      const link = document.createElement("a");
      link.className = "btn discord";
      link.href = "/auth/login";
      link.textContent = "Sign in with Discord";
      app.appendChild(link);

      const dlWrap = document.createElement("div");
      dlWrap.style.marginTop = "14px";
      const dl = document.createElement("a");
      dl.href = "/download";
      dl.textContent = "Download Windows App";
      dl.style.color = "#8b8b95";
      dl.style.fontSize = "13px";
      dl.style.textDecoration = "none";
      dlWrap.appendChild(dl);
      app.appendChild(dlWrap);
    }

    function formatBytes(bytes) {
      if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + " KB";
      return (bytes / (1024 * 1024)).toFixed(1) + " MB";
    }

    async function renderLoggedIn(user) {
      document.body.classList.add("logged-in");
      app.className = "";
      app.innerHTML = "";

      const userMenu = document.createElement("div");
      userMenu.className = "user-menu";
      activeMenu = userMenu;

      const avatarBtn = document.createElement("button");
      avatarBtn.type = "button";
      avatarBtn.className = "avatar-btn";
      avatarBtn.setAttribute("aria-haspopup", "true");
      avatarBtn.setAttribute("aria-expanded", "false");

      const avatarImg = document.createElement("img");
      avatarImg.src = getAvatarUrl(user);
      avatarImg.alt = user.global_name || user.username;
      avatarBtn.appendChild(avatarImg);

      const dropdown = document.createElement("div");
      dropdown.className = "dropdown";

      const displayName = document.createElement("div");
      displayName.className = "dropdown-name";
      displayName.textContent = user.global_name || user.username;
      dropdown.appendChild(displayName);

      if (user.global_name && user.global_name !== user.username) {
        const handleEl = document.createElement("div");
        handleEl.className = "dropdown-handle";
        handleEl.textContent = \`@\${user.username}\`;
        dropdown.appendChild(handleEl);
      }

      const idsWrap = document.createElement("div");
      idsWrap.className = "dropdown-ids";

      if (user.site_id != null) {
        const siteIdEl = document.createElement("div");
        siteIdEl.textContent = \`User ID: \${user.site_id}\`;
        idsWrap.appendChild(siteIdEl);
      }

      const discordIdEl = document.createElement("div");
      discordIdEl.textContent = \`Discord ID: \${user.id}\`;
      idsWrap.appendChild(discordIdEl);
      dropdown.appendChild(idsWrap);

      const actionsWrap = document.createElement("div");
      actionsWrap.className = "dropdown-actions";

      const logoutBtn = document.createElement("button");
      logoutBtn.type = "button";
      logoutBtn.className = "logout-btn";
      logoutBtn.textContent = "Logout";
      logoutBtn.addEventListener("click", async () => {
        await fetch("/auth/logout", { method: "POST" });
        renderLoggedOut();
      });
      actionsWrap.appendChild(logoutBtn);
      dropdown.appendChild(actionsWrap);

      avatarBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        const isOpen = dropdown.classList.toggle("open");
        avatarBtn.setAttribute("aria-expanded", String(isOpen));
      });

      userMenu.appendChild(avatarBtn);
      userMenu.appendChild(dropdown);
      app.appendChild(userMenu);

      const main = document.createElement("main");
      main.className = "container";

      const uploadBox = document.createElement("form");
      uploadBox.className = "box";
      uploadBox.innerHTML = \`
        <div style="margin-bottom:10px;font-weight:600;">Upload Clip</div>
        <div class="row">
          <input type="text" name="title" placeholder="Clip title (optional)" maxlength="120" />
          <input id="clipFileInput" type="file" name="file" accept="video/*,.mp4,.webm,.mov,.mkv" style="display:none;" />
          <button id="browseBtn" type="button">Browse</button>
          <span id="fileNameLabel" class="meta" style="margin:0;max-width:220px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">No file selected</span>
          <button type="submit">Upload</button>
        </div>
        <div id="uploadStatus" class="meta" style="margin-top:8px;"></div>
      \`;
      main.appendChild(uploadBox);

      const clipFileInput = uploadBox.querySelector("#clipFileInput");
      const browseBtn = uploadBox.querySelector("#browseBtn");
      const fileNameLabel = uploadBox.querySelector("#fileNameLabel");
      browseBtn.addEventListener("click", () => clipFileInput.click());
      clipFileInput.addEventListener("change", () => {
        const f = clipFileInput.files && clipFileInput.files[0];
        fileNameLabel.textContent = f ? f.name : "No file selected";
      });

      const clipsHead = document.createElement("div");
      clipsHead.className = "clips-head";
      clipsHead.innerHTML = '<div style="font-size:15px;font-weight:600;color:#f4f4f6;">Clips</div><a href="/download" class="btn clip-btn" style="color:#d4d4dc;">Download Windows App</a>';
      main.appendChild(clipsHead);

      const clipsContainer = document.createElement("div");
      clipsContainer.className = "clips";
      main.appendChild(clipsContainer);
      app.appendChild(main);

      const modal = document.createElement("dialog");
      modal.className = "player-modal";
      modal.innerHTML = \`
        <div class="player-head">
          <div id="modalTitle" style="font-weight:600;font-size:15px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"></div>
          <button id="modalClose" type="button" class="clip-btn">Close</button>
        </div>
        <video id="modalVideo" class="player-video" controls playsinline></video>
      \`;
      app.appendChild(modal);

      const modalVideo = modal.querySelector("#modalVideo");
      const modalTitle = modal.querySelector("#modalTitle");
      const closeModal = () => {
        modalVideo.pause();
        modalVideo.removeAttribute("src");
        modalVideo.load();
        modal.close();
      };
      modal.querySelector("#modalClose").addEventListener("click", closeModal);
      modal.addEventListener("click", (e) => {
        if (e.target === modal) closeModal();
      });
      modal.addEventListener("cancel", (e) => {
        e.preventDefault();
        closeModal();
      });

      function openClipModal(clip) {
        modalTitle.textContent = clip.title;
        modalVideo.src = \`/api/clips/\${clip.id}/video\`;
        modal.showModal();
        modalVideo.play().catch(() => {});
      }

      const statusEl = uploadBox.querySelector("#uploadStatus");

      uploadBox.addEventListener("submit", async (e) => {
        e.preventDefault();
        const pickedFile = clipFileInput.files ? clipFileInput.files[0] : null;
        if (!pickedFile) {
          statusEl.textContent = "Please choose a video file first.";
          return;
        }
        const formData = new FormData(uploadBox);
        const submitBtn = uploadBox.querySelector("button[type=submit]");
        submitBtn.disabled = true;
        statusEl.textContent = "Uploading...";
        try {
          const meta = await extractVideoPreview(pickedFile);
          if (meta.duration) formData.set("duration_seconds", meta.duration.toFixed(1));
          if (meta.width) formData.set("width", String(meta.width));
          if (meta.height) formData.set("height", String(meta.height));
          if (meta.thumbBlob) formData.set("thumbnail", meta.thumbBlob, "thumb.jpg");
          const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
          if (tz) formData.set("taken_tz", tz);
          const res = await fetch("/api/clips", { method: "POST", body: formData });
          const payload = await res.json();
          if (!res.ok) {
            statusEl.textContent = payload.error || "Upload failed.";
          } else {
            statusEl.textContent = "Uploaded.";
            uploadBox.reset();
            fileNameLabel.textContent = "No file selected";
            await loadClips(clipsContainer, openClipModal);
          }
        } catch {
          statusEl.textContent = "Upload failed.";
        } finally {
          submitBtn.disabled = false;
        }
      });

      await loadClips(clipsContainer, openClipModal);

      document.addEventListener("visibilitychange", () => {
        if (document.visibilityState === "visible" && activeMenu) {
          loadClips(clipsContainer, openClipModal);
        }
      });
    }

    function extractVideoPreview(file) {
      return new Promise((resolve) => {
        const video = document.createElement("video");
        const url = URL.createObjectURL(file);
        let settled = false;
        const finish = (out) => {
          if (settled) return;
          settled = true;
          URL.revokeObjectURL(url);
          resolve(out);
        };
        setTimeout(() => finish({}), 3000);
        video.muted = true;
        video.preload = "metadata";
        video.src = url;
        video.onloadedmetadata = () => {
          const target = video.duration > 1 ? 0.8 : 0.1;
          video.currentTime = Math.min(target, video.duration || 0);
        };
        video.onseeked = () => {
          try {
            const w = video.videoWidth || 480;
            const h = video.videoHeight || 270;
            const scale = Math.min(1, 480 / w);
            const canvas = document.createElement("canvas");
            canvas.width = Math.round(w * scale);
            canvas.height = Math.round(h * scale);
            canvas.getContext("2d").drawImage(video, 0, 0, canvas.width, canvas.height);
            canvas.toBlob((blob) => {
              finish({ duration: video.duration || 0, width: video.videoWidth, height: video.videoHeight, thumbBlob: blob });
            }, "image/jpeg", 0.82);
          } catch {
            finish({ duration: video.duration || 0, width: video.videoWidth, height: video.videoHeight });
          }
        };
        video.onerror = () => finish({});
      });
    }

    function formatDuration(sec) {
      if (!sec || sec <= 0) return "--:--";
      const total = Math.round(sec);
      const mins = Math.floor(total / 60);
      const rem = total % 60;
      return \`\${mins}:\${String(rem).padStart(2, "0")}\`;
    }

    async function loadClips(container, openClipModal) {
      container.innerHTML = '<div class="meta">Loading clips...</div>';
      const res = await fetch("/api/clips");
      if (!res.ok) {
        container.innerHTML = '<div class="meta">Could not load clips.</div>';
        return;
      }
      const data = await res.json();
      const clips = data.clips || [];
      container.innerHTML = "";

      if (clips.length === 0) {
        container.innerHTML = '<div class="meta">No clips yet.</div>';
        return;
      }

      for (const clip of clips) {
        const card = document.createElement("div");
        card.className = "clip";

        const thumbWrap = document.createElement("div");
        thumbWrap.className = "thumb-wrap";
        thumbWrap.addEventListener("click", () => openClipModal(clip));

        const img = document.createElement("img");
        img.src = \`/api/clips/\${clip.id}/thumbnail\`;
        img.alt = clip.title;
        img.onerror = () => {
          img.remove();
          const previewVid = document.createElement("video");
          previewVid.muted = true;
          previewVid.playsInline = true;
          previewVid.preload = "metadata";
          previewVid.src = \`/api/clips/\${clip.id}/video#t=0.5\`;
          thumbWrap.prepend(previewVid);
        };
        thumbWrap.appendChild(img);

        const badge = document.createElement("div");
        badge.className = clip.is_public ? "badge shared" : "badge";
        badge.textContent = clip.is_public ? "Cloud · Shared" : "Cloud";
        thumbWrap.appendChild(badge);

        if (clip.duration_seconds) {
          const dur = document.createElement("div");
          dur.className = "dur-pill";
          dur.textContent = formatDuration(clip.duration_seconds);
          thumbWrap.appendChild(dur);
        }

        const playOverlay = document.createElement("div");
        playOverlay.className = "play-overlay";
        playOverlay.innerHTML = '<div class="play-circle">▶</div>';
        thumbWrap.appendChild(playOverlay);

        const title = document.createElement("div");
        title.className = "clip-title";
        title.textContent = clip.title;

        const sub = document.createElement("div");
        sub.className = "clip-sub";
        sub.textContent = \`\${formatBytes(clip.size_bytes)} · \${new Date(clip.created_at).toLocaleString()}\`;

        const actions = document.createElement("div");
        actions.className = "row";

        const shareBtn = document.createElement("button");
        shareBtn.className = "clip-btn share";
        shareBtn.textContent = clip.is_public ? "Copy Link" : "Share";
        shareBtn.addEventListener("click", async () => {
          shareBtn.disabled = true;
          try {
            let shareUrl = clip.share_url;
            if (!shareUrl) {
              const sRes = await fetch(\`/api/clips/\${clip.id}/share\`, { method: "POST" });
              if (!sRes.ok) return;
              const sData = await sRes.json();
              shareUrl = sData.share_url;
              clip.is_public = 1;
              clip.share_url = shareUrl;
              badge.className = "badge shared";
              badge.textContent = "Cloud · Shared";
            }
            if (shareUrl && navigator.clipboard) {
              await navigator.clipboard.writeText(shareUrl);
              shareBtn.textContent = "Copied!";
              setTimeout(() => { shareBtn.textContent = "Copy Link"; }, 1800);
            } else if (shareUrl) {
              prompt("Share link:", shareUrl);
              shareBtn.textContent = "Copy Link";
            }
          } finally {
            shareBtn.disabled = false;
          }
        });

        const delBtn = document.createElement("button");
        delBtn.className = "danger clip-btn";
        delBtn.textContent = "Delete";
        delBtn.addEventListener("click", async () => {
          delBtn.disabled = true;
          const delRes = await fetch(\`/api/clips/\${clip.id}\`, { method: "DELETE" });
          if (delRes.ok) {
            await loadClips(container, openClipModal);
          } else {
            delBtn.disabled = false;
          }
        });

        actions.appendChild(shareBtn);
        actions.appendChild(delBtn);

        card.appendChild(thumbWrap);
        card.appendChild(title);
        card.appendChild(sub);
        card.appendChild(actions);
        container.appendChild(card);
      }
    }

    init();
  </script>
</body>
</html>`;
