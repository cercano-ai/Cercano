# Cercano website

The single-page website for Cercano. One source tree supports both the existing
Sites deployment and a static GitHub Pages export.

```bash
npm install
npm run dev
npm test
npm run test:pages
```

The page source lives in `app/`. Theme colors mirror the CLI's `cr4k3r_j4x`
and `daylight` palettes.

The site's package-manager commands install the agent and terminal client.
The Avalonia desktop client is a separate internal beta. See the repository's
[beta guide](../docs/features/desktop/README.md) and
[macOS source build and launcher](../docs/features/desktop/launch.md), not the
website's install options.

## GitHub Pages

`npm run build:pages` generates a static export in `out/`, configured for the
project URL `https://cercano-ai.github.io/Cercano/`. The export includes the
`/Cercano` base path in framework and video URLs.

The repository workflow at `.github/workflows/pages.yml` builds, verifies, and
deploys that directory whenever website files change on `main`. Deployment requires GitHub Pages to be configured for GitHub Actions;
workflow source alone does not verify the live repository setting or a successful
deployment. Repository administrators (including forks) must enable GitHub Actions under **Settings → Pages → Build and deployment → Source**.

When a custom domain is introduced, update `NEXT_PUBLIC_BASE_PATH` and
`NEXT_PUBLIC_SITE_URL` in the `build:pages` script together.
