// One document from upload to a signed PDF, with the real engine, key and time-stamping service.
// Two programs that share no code with the platform then check the result: pdfsig and OpenSSL.
const assert = require("node:assert/strict");
const { execFileSync, spawnSync } = require("node:child_process");
const { writeFileSync } = require("node:fs");
const path = require("node:path");
const {
  OPENSSL,
  client,
  pdf,
  pdfsig,
  secret,
  seed,
  start,
  until,
} = require("./platform-stack.cjs");

(async () => {
  const began = Date.now();
  const said = (what) =>
    console.log(`${((Date.now() - began) / 1000).toFixed(1)}s ${what}`);
  const stack = await start();
  try {
    const { origin, admin, keys } = stack;
    const tool = (name, ...args) => {
      const done = spawnSync(name, args, { cwd: keys, encoding: "utf8" });
      if (done.error) throw done.error; // A missing tool must not look like a pass.
      return { ok: done.status === 0, text: done.stdout + done.stderr };
    };
    const { fin } = await seed(origin, admin);
    const root = await client(origin, admin.login, admin.password);
    const settle = async (person) => {
      const call = await client(origin, person.login, person.password);
      await call("POST", "/api/auth/password", {
        current: person.password,
        next: person.next,
      });
      person.password = person.next;
      return call;
    };
    const boss = await settle(fin);
    const spaces = await boss("GET", "/api/spaces");
    const space = spaces.find((s) => s.name === fin.space);
    const department = (await root("GET", "/api/admin/departments")).find(
      (d) => d.name === fin.space,
    );
    const writer = {
      login: "writer-" + fin.login,
      name: "黃怡君",
      password: secret(),
      next: secret(),
    };
    const made = await root("POST", "/api/admin/people", {
      login: writer.login,
      name: writer.name,
      password: writer.password,
    });
    await root(
      "PUT",
      `/api/admin/people/${made.id}/positions`,
      [{ departmentId: department.id, kind: "Primary", from: "2020-01-01" }],
      made.revision,
    );
    const member = await settle(writer);
    const type = (await member("GET", "/api/document-types")).find(
      (t) => t.name === "公告",
    );

    const upload = async (name, body, documentId, baseVersion) => {
      const { id } = await member("POST", "/api/uploads", {
        spaceId: space.id,
        name,
        size: body.length,
        documentId,
        baseVersion,
      });
      await member.raw("PUT", `/api/uploads/${id}/chunks/1`, body, {});
      return member("POST", `/api/uploads/${id}/complete`, {});
    };
    const view = (id) => member("GET", "/api/documents/" + id);
    const inspected = (ids) =>
      until(async () => {
        const v = (await view(ids.documentId)).versions.find(
          (x) => x.id === ids.versionId,
        );
        return v.safety === "Available";
      }, "The inspected version");
    const reached = async (id, state) => {
      let last;
      await until(
        async () => {
          last = await member("GET", "/api/approvals/" + id);
          return last.state === state || last.state === "Failed";
        },
        `State ${state} (last: ${JSON.stringify(last)})`,
      );
      assert.equal(last.state, state, last.problem);
      return last;
    };
    const publish = async (versionId) => {
      const { id } = await member("POST", "/api/approvals", {
        kind: "Publish",
        versionId,
        reason: "年度修訂",
      });
      const open = await reached(id, "Open");
      const page = await boss.raw("GET", `/api/approvals/${id}/pages/1`);
      assert.equal(page.subarray(8, 12).toString(), "WEBP");
      return { id, open };
    };
    const approve = async (id) => {
      await boss("POST", "/api/auth/confirm", { password: fin.password });
      await boss("POST", `/api/approvals/${id}/approve`, { comment: "同意" });
      const done = await reached(id, "Done");
      assert.ok(done.rendition.signedAt);
    };
    const download = async (versionId) => {
      const link = await member(
        "POST",
        `/api/versions/${versionId}/signed`,
        {},
      );
      return member.raw("GET", link.url);
    };

    const source = pdf(
      "Rule one stays the same.",
      "The limit is 10000 dollars.",
    );
    const first = await upload("採購公告.pdf", source);
    await inspected(first);
    const seen = await view(first.documentId);
    await member(
      "PATCH",
      "/api/documents/" + first.documentId,
      {
        name: seen.name,
        responsibleId: seen.responsible.id,
        folderId: seen.folderId,
        typeId: type.id,
      },
      seen.revision,
    );
    const one = await publish(first.versionId);
    said("final PDF ready, signer asked");
    await approve(one.id);
    said("signed, time-stamped and checked by the engine");

    const signed = await download(first.versionId);
    assert.deepEqual(signed.subarray(0, source.length), source);
    writeFileSync(path.join(keys, "signed.pdf"), signed);
    const check = (name) => pdfsig(keys, name);
    const report = check("signed.pdf");
    for (const word of [
      "Signature is Valid",
      "Certificate is Trusted",
      "Total document signed",
      "示範股份有限公司",
    ])
      assert.match(report, new RegExp(word));
    const [, a, b, c] = signed
      .toString("latin1")
      .match(/\/ByteRange\s*\[\s*0 (\d+) (\d+) (\d+)/)
      .map(Number);
    assert.equal(b + c, signed.length);
    writeFileSync(
      path.join(keys, "content"),
      Buffer.concat([signed.subarray(0, a), signed.subarray(b)]),
    );
    writeFileSync(
      path.join(keys, "cms"),
      Buffer.from(signed.subarray(a + 1, b - 1).toString(), "hex"),
    );
    const cms = tool(
      OPENSSL,
      ...["cms", "-verify", "-cades", "-binary", "-inform", "DER"],
      ...["-in", "cms", "-content", "content", "-CAfile", "root.pem"],
      ...["-purpose", "any", "-out", "ignored"],
    );
    assert.ok(cms.ok, cms.text);
    const text = tool("pdftotext", "-f", "2", "signed.pdf", "-").text;
    for (const word of [
      "簽核紀錄",
      "採購公告.pdf",
      "陳惠如",
      "直屬主管",
      "不具效力",
    ])
      assert.ok(text.includes(word), word + " is missing from:\n" + text);
    said("pdfsig and OpenSSL accept it");

    signed[signed.indexOf("10000")] ^= 1;
    writeFileSync(path.join(keys, "changed.pdf"), signed);
    assert.doesNotMatch(check("changed.pdf"), /Signature is Valid/);
    said("one changed byte is noticed");

    const second = await upload(
      "採購公告.pdf",
      pdf("Rule one stays the same.", "The limit is 50000 dollars."),
      first.documentId,
      1,
    );
    await inspected(second);
    const two = await publish(second.versionId);
    assert.equal(two.open.rendition.changes, 1);
    const { changes } = await boss("GET", `/api/approvals/${two.id}/diff`);
    const words = changes[0].parts.filter((p) => p.kind !== "same");
    assert.deepEqual(
      words.map((p) => `${p.kind} ${p.text}`),
      ["removed 10000", "added 50000"],
    );
    await approve(two.id);
    said("the next version shows its one change and is signed too");
    if (process.env.KEEP)
      for (const name of ["signed.pdf", "root.pem"])
        execFileSync("cp", [path.join(keys, name), process.env.KEEP]);
    console.log("Company signature works from upload to download.");
  } finally {
    stack.stop();
  }
})().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
