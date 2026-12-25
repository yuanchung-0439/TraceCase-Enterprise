// Company sign-in with a provider that speaks the real protocol: discovery, PKCE, signed tokens and single-use codes.
const assert = require("node:assert/strict");
const {
  createHash,
  generateKeyPairSync,
  randomBytes,
  sign,
} = require("node:crypto");
const http = require("node:http");
const { chromium } = require("playwright");
const { client, close, secret, start } = require("./platform-stack.cjs");

/** Signs in whoever `provider.person` names, without asking. Refuses everything a careful provider refuses. */
async function startProvider(clientSecret) {
  const { privateKey, publicKey } = generateKeyPairSync("rsa", {
    modulusLength: 2048,
  });
  const base64 = (data) => Buffer.from(data).toString("base64url");
  const jwt = (claims) => {
    const head = base64(JSON.stringify({ alg: "RS256", kid: "one" }));
    const body = `${head}.${base64(JSON.stringify(claims))}`;
    return `${body}.${base64(sign("RSA-SHA256", Buffer.from(body), privateKey))}`;
  };
  const codes = new Map();
  const provider = { person: "", redirectUri: "", asked: [] };
  const server = http.createServer(async (request, answer) => {
    const url = new URL(request.url, provider.issuer);
    const json = (status, value) =>
      answer
        .writeHead(status, { "Content-Type": "application/json" })
        .end(JSON.stringify(value));
    if (url.pathname === "/.well-known/openid-configuration")
      return json(200, {
        issuer: provider.issuer,
        authorization_endpoint: provider.issuer + "/authorize",
        token_endpoint: provider.issuer + "/token",
        jwks_uri: provider.issuer + "/keys",
        response_types_supported: ["code"],
        subject_types_supported: ["public"],
        id_token_signing_alg_values_supported: ["RS256"],
      });
    if (url.pathname === "/keys")
      return json(200, {
        keys: [
          {
            ...publicKey.export({ format: "jwk" }),
            ...{ kid: "one", use: "sig", alg: "RS256" },
          },
        ],
      });
    if (url.pathname === "/authorize") {
      const q = Object.fromEntries(url.searchParams);
      provider.asked.push(q);
      const sound =
        q.client_id === "tracecase" &&
        q.redirect_uri === provider.redirectUri &&
        q.code_challenge_method === "S256";
      if (!sound) return json(400, { error: "invalid_request" });
      const code = randomBytes(16).toString("hex");
      codes.set(code, { ...q, sub: provider.person });
      const back = new URL(q.redirect_uri);
      back.searchParams.set("code", code);
      back.searchParams.set("state", q.state);
      return answer.writeHead(302, { Location: back.href }).end();
    }
    if (url.pathname === "/token") {
      let text = "";
      for await (const part of request) text += part;
      const form = new URLSearchParams(text);
      const asked = codes.get(form.get("code"));
      codes.delete(form.get("code"));
      const proof = createHash("sha256")
        .update(form.get("code_verifier") ?? "")
        .digest("base64url");
      const sound =
        asked &&
        form.get("client_secret") === clientSecret &&
        form.get("redirect_uri") === asked.redirect_uri &&
        proof === asked.code_challenge;
      if (!sound) return json(400, { error: "invalid_grant" });
      const now = Math.floor(Date.now() / 1000);
      const id_token = jwt({
        ...{ iss: provider.issuer, aud: "tracecase", sub: asked.sub },
        ...{ nonce: asked.nonce, iat: now, auth_time: now, exp: now + 300 },
      });
      return json(200, { access_token: "x", token_type: "Bearer", id_token });
    }
    json(404, {});
  });
  await new Promise((ready) => server.listen(0, "127.0.0.1", ready));
  provider.issuer = "http://127.0.0.1:" + server.address().port;
  provider.stop = () => server.close();
  return provider;
}

(async () => {
  const clientSecret = secret();
  const provider = await startProvider(clientSecret);
  let stack, browser;
  try {
    stack = await start((origin) => {
      provider.redirectUri = origin + "/signin-oidc";
      return {
        Oidc__Authority: provider.issuer,
        Oidc__ClientId: "tracecase",
        Oidc__ClientSecret: clientSecret,
      };
    });
    const { origin, admin, sql } = stack;
    const root = await client(origin, admin.login, admin.password);
    const made = await root("POST", "/api/admin/people", {
      ...{ login: "amy", name: "陳惠如" },
      ...{ issuer: provider.issuer, subject: "amy-1" },
    });
    browser = await chromium.launch({
      channel: process.env.BROWSER_CHANNEL || undefined,
    });
    const context = await browser.newContext({ baseURL: origin });
    const page = await context.newPage();
    page.setDefaultTimeout(15000);
    const enter = async () => {
      await page.goto("/");
      await page.getByRole("link", { name: "使用公司帳號登入" }).click();
    };

    provider.person = "stranger";
    await enter();
    await page.getByText("這個公司帳號尚未開通").waitFor();
    console.log("1 a company account that nobody registered stays outside");

    provider.person = "amy-1";
    await enter();
    await page.getByText("陳惠如").first().waitFor();
    console.log("2 a registered person is in, without a platform password");

    const confirmed = () =>
      sql("select count(*) from sessions where confirmed_at is not null");
    const confirm = "/api/auth/external/confirm?to=/approvals";
    provider.person = "stranger";
    await page.goto(confirm);
    assert.match(page.url(), /confirm=failed/);
    assert.equal(confirmed(), "0");
    provider.person = "amy-1";
    await page.goto(confirm);
    assert.equal(new URL(page.url()).pathname, "/approvals");
    assert.equal(confirmed(), "1");
    const { prompt, max_age } = provider.asked.at(-1);
    assert.deepEqual([prompt, max_age], ["login", "0"]);
    console.log("3 confirming again needs the same person");

    await root(
      ...["PATCH", "/api/admin/people/" + made.id],
      ...[{ active: false }, made.revision],
    );
    await page.reload();
    await page.getByRole("link", { name: "使用公司帳號登入" }).waitFor();
    await enter();
    await page.getByText("這個公司帳號尚未開通").waitFor();
    console.log("4 a disabled account is out at once and cannot return");
  } finally {
    await close(browser);
    stack?.stop();
    provider.stop();
  }
  process.exit(0);
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
