// ClamAV looks at every new file. Needs about 2 GB of memory and the internet for definitions, so it is not part of the usual checks:
// REQUIRE_ANTIVIRUS=true CHECKS=antivirus tests/failover.sh
const assert = require("node:assert/strict");
const { createHash } = require("node:crypto");
const { client, enter, seed } = require("./platform-stack.cjs");
const { BASE_URL, pause } = require("./containers.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD } = process.env;
// The harmless file that every scanner reports. In two parts, so that nobody's scanner reports this one.
const EICAR =
  "X5O!P%@AP[4\\PZX54(P^)7CC)7}$" + "EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const { call, space } = await enter(BASE_URL, people.fin);
  const { id } = (await call("GET", "/api/spaces")).find(
    (s) => s.name === space,
  );
  const judged = async (name, body) => {
    const ticket = await call("POST", "/api/uploads", {
      ...{ spaceId: id, name, size: body.length },
    });
    for (let n = 0; n * ticket.chunkSize < body.length; n++)
      await call.raw(
        "PUT",
        `/api/uploads/${ticket.id}/chunks/${n + 1}`,
        body.subarray(n * ticket.chunkSize, (n + 1) * ticket.chunkSize),
      );
    const { documentId } = await call(
      "POST",
      `/api/uploads/${ticket.id}/complete`,
      { sha256: createHash("sha256").update(body).digest("hex") },
    );
    for (let i = 0; i < 240; i++) {
      const { versions } = await call("GET", "/api/documents/" + documentId);
      if (versions[0].safety !== "Checking")
        return [versions[0].safety, versions[0].reason];
      await pause(0.5);
    }
    throw Error(name + " was not judged");
  };
  assert.deepEqual(await judged("會議.txt", Buffer.from("每週例會。")), [
    "Available",
    null,
  ]);
  assert.deepEqual(await judged("附件.txt", Buffer.from(EICAR)), [
    "Blocked",
    "malware",
  ]);
  // Larger than what the platform reads itself. The scanner still gets all of it.
  const large = Buffer.alloc(60 * 1024 * 1024, "會議紀錄\n");
  assert.deepEqual(await judged("匯出.txt", large), ["NeedsReview", "opaque"]);
  console.log("1 clean files pass, a virus is blocked, a large file is read");
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
