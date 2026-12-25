// Five people type 50 numbered paragraphs each into one file at the same time, three times over.
// CHECKS=editor-load tests/failover.sh
const assert = require("node:assert/strict");
const { launch, office, openEditor } = require("./editor-page.cjs");
const { client, enter, join, seed } = require("./platform-stack.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, BASE_URL } = process.env;
const [PEOPLE, LINES, ROUNDS] = [5, 50, 3];

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const root = await client(BASE_URL, admin.login, admin.password);
  const boss = await enter(BASE_URL, people.fin);
  const team = [boss];
  while (team.length < PEOPLE)
    team.push(
      await join(
        ...[BASE_URL, root, people, "typist" + team.length],
        ...["同仁" + team.length, boss.space],
      ),
    );
  const { available, file, newest, text } = await office(boss);
  const browser = await launch();
  for (let round = 1; round <= ROUNDS; round++) {
    // Everyone has a paragraph of their own to start from, like people working on different sections.
    const starts = team.map((_, n) => `第${n + 1}節`);
    const id = await file(`壓力測試${round}.docx`, ...starts);
    const places = await Promise.all(
      team.map((person) => openEditor(browser, person, id)),
    );
    for (const [n, place] of places.entries()) {
      await place.focus();
      for (let up = PEOPLE - 1; up > n; up--)
        await place.page.keyboard.press("ArrowUp");
      await place.page.keyboard.press("End");
    }
    const started = Date.now();
    const lines = (n) =>
      Array.from({ length: LINES }, (_, i) => `人${n + 1}段${i + 1}。`);
    await Promise.all(places.map((place, n) => place.type(...lines(n))));
    const typed = Date.now();
    await Promise.all(places.map((place) => place.leave()));
    await available(id, 2);
    const written = (await text(id)).split("\n");
    team.forEach((_, n) => {
      // All there, whole, and in the order they were typed.
      const own = written.filter((l) => l.startsWith(`人${n + 1}段`));
      assert.deepEqual(own, lines(n));
    });
    assert.equal((await newest(id)).editors.length, PEOPLE);
    console.log(
      `round ${round}: ${PEOPLE * LINES} paragraphs, typed in ${Math.round((typed - started) / 1000)} s, new version ${Math.round((Date.now() - typed) / 1000)} s after leaving`,
    );
  }
  process.exit(); // Closing Chrome may wait for its own updater.
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
