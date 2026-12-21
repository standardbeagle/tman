import { getViteConfig } from "astro/config";
import astroConfig from "./astro.config.mjs";

// The site has no @types/node; this is the one piece of it the config reads.
declare const process: { env: Record<string, string | undefined> };

/**
 * Workers follow the cores the run booked, never the host's. vitest's default is one worker per
 * host CPU less one, so a run booked at 2 cores on a 32-core runner would start 31. fleet-run sets
 * FLEET_RUN_CORES to the booking; CI runners set FLEET_CI_CORES; both (and tman) set
 * DOTNET_PROCESSOR_COUNT, the fallback. With none of them set (a developer laptop, a hosted GitHub
 * runner) there is no booking to honour, so vitest keeps its own default. vitest 4 has no
 * minWorkers, so nothing can raise the floor above this.
 */
const bookedCores =
  [process.env.FLEET_RUN_CORES, process.env.FLEET_CI_CORES, process.env.DOTNET_PROCESSOR_COUNT]
    .map((v) => Math.floor(Number(v)))
    .find((n) => n > 0);

/**
 * The deploy base comes from `astro.config.mjs`, not from a literal here.
 *
 * `src/lib/site.ts` builds every canonical, og:url, and sitemap `<loc>` from
 * `import.meta.env.BASE_URL`, which Vite derives from `base`. `getViteConfig` does not carry
 * Astro's `base` across on its own, so without this the tests ran against `/` and asserted URLs the
 * site never ships — which is exactly what they caught on their first run. Reading it from the same
 * file the build reads means the two cannot drift apart.
 */
export default getViteConfig({
  base: astroConfig.base,
  test: {
    include: ["tests/**/*.test.ts"],
    maxWorkers: bookedCores,
    // vitest assembles its own import.meta.env and defaults BASE_URL to "/", ignoring both `base`
    // above and a `define`, and leaves SITE unset. `env` is the hook it does read — both values
    // still come from the Astro config, so there is no second place to update.
    env: { BASE_URL: astroConfig.base, SITE: astroConfig.site },
  },
});
