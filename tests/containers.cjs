// Controls the containers of the platform that failover.sh started.
const { execFileSync } = require("node:child_process");

const { BASE_URL, PLATFORM_PROJECT } = process.env;
const docker = (...args) =>
  execFileSync("docker", args, { encoding: "utf8" }).trim();
const container = (service) =>
  docker(
    ...[
      "ps",
      "-aq",
      "--filter",
      "label=com.docker.compose.project=" + PLATFORM_PROJECT,
    ],
    ...["--filter", "label=com.docker.compose.service=" + service],
  ).split("\n")[0];
const pause = (seconds) => new Promise((r) => setTimeout(r, seconds * 1000));
async function until(check, what, seconds = 60) {
  for (let i = 0; i < seconds * 2; i++) {
    if (await check()) return;
    await pause(0.5);
  }
  throw Error("Waited too long: " + what);
}
// Asks at the entrance meanwhile, as people do. It rests a server that refused for 5 seconds, so its answer counts too.
const healthy = (service) =>
  until(
    async () =>
      (await fetch(BASE_URL + "/health/ready")).ok &&
      docker(
        "inspect",
        "-f",
        "{{.State.Health.Status}}",
        container(service),
      ) === "healthy",
    service,
  );
module.exports = { BASE_URL, container, docker, healthy, pause, until };
