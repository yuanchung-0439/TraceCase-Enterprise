// Opens the real online editor inside a page of the platform, so its own rules about frames and forms apply.
const assert = require("node:assert/strict");
const { chromium } = require("playwright");
const { BASE_URL, pause, until } = require("./containers.cjs");
const { docx, docxText } = require("./platform-stack.cjs");

exports.launch = () =>
  chromium.launch({ channel: process.env.BROWSER_CHANNEL || undefined });

/** Word files in the space of one person. */
exports.office = async ({ call, space: name }) => {
  const space = (await call("GET", "/api/spaces")).find((s) => s.name === name);
  const newest = async (id) =>
    (await call("GET", "/api/documents/" + id)).versions[0];
  const available = (id, number) =>
    until(
      async () => {
        const v = await newest(id);
        assert.notEqual(v.safety, "Blocked", v.reason);
        return v.number === number && v.safety === "Available";
      },
      "version " + number,
      90,
    );
  const file = async (name, ...lines) => {
    const body = docx(...lines);
    const { id } = await call("POST", "/api/uploads", {
      spaceId: space.id,
      name,
      size: body.length,
    });
    await call.raw("PUT", `/api/uploads/${id}/chunks/1`, body);
    const made = await call("POST", `/api/uploads/${id}/complete`, {});
    await available(made.documentId, 1);
    return made.documentId;
  };
  const text = async (id) => {
    const { url } = await call(
      "POST",
      `/api/versions/${(await newest(id)).id}/download`,
      {},
    );
    return docxText(await call.raw("GET", url));
  };
  return { available, file, newest, text };
};

exports.openEditor = async (browser, person, id) => {
  const ticket = await person.call("POST", `/api/documents/${id}/edit`);
  const page = await browser.newPage();
  await page.goto(BASE_URL);
  await page.evaluate(({ action, token, tokenTtl }) => {
    document.body.innerHTML = `<form method="post" target="editor"><input name="access_token"><input name="access_token_ttl"></form><iframe name="editor"></iframe>`;
    const [form, frame] = document.body.children;
    frame.width = 1200;
    frame.height = 650;
    window.heard = [];
    window.say = (MessageId, Values) =>
      frame.contentWindow.postMessage(
        JSON.stringify({ MessageId, SendTime: Date.now(), Values }),
        new URL(action).origin,
      );
    addEventListener("message", (e) => {
      if (typeof e.data !== "string") return;
      const { MessageId, Values } = JSON.parse(e.data);
      heard.push(MessageId + " " + (Values?.Status ?? ""));
      if (Values?.Status === "Frame_Ready") say("Host_PostmessageReady");
    });
    form.action = action;
    form.elements[0].value = token;
    form.elements[1].value = tokenTtl;
    form.submit();
  }, ticket);
  await page
    .waitForFunction(
      () => heard.includes("App_LoadingStatus Document_Loaded"),
      null,
      { timeout: 45_000 },
    )
    .catch(async (e) => {
      const heard = await page.evaluate(() => window.heard.join());
      throw Error(`The editor did not open: ${heard} ${e}`);
    });
  await pause(1);
  const seen = (left) =>
    person.call("POST", `/api/documents/${id}/editors`, {
      seat: ticket.seat,
      left,
    });
  return {
    token: ticket.token,
    page,
    /** To the end of the document. */
    focus: async () => {
      await page.mouse.click(600, 420);
      await page.keyboard.press("Control+End");
    },
    type: async (...lines) => {
      for (const line of lines) {
        await page.keyboard.press("Enter");
        await page.keyboard.type(line, { delay: 10 });
      }
    },
    save: () =>
      page.evaluate(() =>
        say("Action_Save", {
          DontTerminateEdit: true,
          DontSaveIfUnmodified: true,
        }),
      ),
    leave: async () => {
      await seen(true);
      await page.close();
    },
  };
};
