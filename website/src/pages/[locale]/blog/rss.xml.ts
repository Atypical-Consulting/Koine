// Per-locale blog RSS feeds as *static* endpoints (issue #959).
//
// Sibling of `../../blog/rss.xml.ts` (the default-locale feed; see that file for why the feed
// is a static `.xml` endpoint rather than starlight-blog's dynamic `/[...prefix]/rss.xml`
// route: static file-extension routes are exempt from `trailingSlash: 'always'` — issue #948).
//
// A single `[locale]` segment (NOT a `[...spread]`) keeps the same exemption. `getStaticPaths`
// takes every feed starlight-blog's own route would emit (one per configured Starlight locale)
// and drops the first, default-locale one that the sibling endpoint already serves. The site is
// single-locale today (astro.config.mjs has no `locales`), so this yields no paths and emits
// nothing; once `locales` is added, `dist/<locale>/blog/rss.xml` appears with no further change.
import type { APIRoute, GetStaticPaths } from 'astro';
import { GET as blogRSSHandler, getStaticPaths as getBlogRSSStaticPaths } from 'starlight-blog/routes/rss';

const localeOf = (prefix: unknown) => String(prefix).split('/')[0];

export const getStaticPaths = (() =>
  getBlogRSSStaticPaths()
    .slice(1)
    .map(({ params }) => ({ params: { locale: localeOf(params['prefix']) } }))) satisfies GetStaticPaths;

export const GET: APIRoute = (context) => {
  const match = getBlogRSSStaticPaths().find(({ params }) => localeOf(params['prefix']) === context.params['locale']);
  context.params['prefix'] = match?.params['prefix'];
  return blogRSSHandler(context);
};
