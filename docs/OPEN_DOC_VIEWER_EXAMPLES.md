# OpenDocViewer Example CSP Notes

This note covers the host-side Content Security Policy requirements for the
OpenModulePlatform OpenDocViewer embed examples.

It is intentionally narrower than the full OpenDocViewer deployment guidance:

- this document is about the OMP host pages that embed the viewer
- OpenDocViewer's own CSP is configured separately in the viewer deployment
- `frame-ancestors` for the viewer must be emitted by the viewer response, not
  by the OMP host page

## Which examples this covers

The current examples are:

- `examples/WebAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`
- `examples/ServiceAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`
- `examples/WorkerAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`
- `examples/WebAppBlazorModule/WebApp/Components/Pages/OpenDocViewerDemo.razor`

All four examples embed OpenDocViewer in an `<iframe>` and start the default
sample document through `?sessionurl=` pointing at the host-owned
`/opendocviewer-demo/bundle` endpoint.

## Minimum host-side CSP requirements

For the default OMP examples, the host page CSP must allow:

- the viewer origin in `frame-src` or `child-src`
- the inline example script blocks in `script-src`, for as long as the pages
  contain them

That means:

- same-origin viewer deployments can usually use `frame-src 'self'`
- cross-origin viewer deployments must add the exact viewer origin
- the shared baseline policy allows the inline blocks through `'unsafe-inline'`;
  move the blocks to static JavaScript before an app enforces a policy without it

## Example-specific notes

### Razor Pages examples

These files contain inline `<script>` blocks today:

- `examples/WebAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`
- `examples/ServiceAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`
- `examples/WorkerAppModule/WebApp/Pages/OpenDocViewerDemo.cshtml`

The platform emits a CSP for these apps by default: report-only, with
`script-src 'self' 'unsafe-inline'` in the shared baseline, so the inline blocks
work unchanged. See [CONTENT_SECURITY_POLICY.md](CONTENT_SECURITY_POLICY.md).
Before an app enforces a policy without `'unsafe-inline'`, move the inline blocks
to static JavaScript with `application/json` data blocks as described there. The
configured policy is a static string and the pages render no nonce attribute, so
a per-response nonce requires custom code in the host's own pipeline and pages.
A fixed hash is usually not workable for the bootstrap block, because it contains
the rendered bundle JSON and changes per request.

The `WebAppModule` example also includes a second inline script for the local
file picker flow. It contains no server-rendered data and can move to a static
file as it is.

### Blazor example

`examples/WebAppBlazorModule/WebApp/Components/Pages/OpenDocViewerDemo.razor`
does not add inline bootstrap script in the component itself. From the
OpenDocViewer integration alone, the host page only needs to allow the iframe
source in `frame-src` or `child-src`.

Normal Blazor or site-level CSP requirements still apply to the rest of the
application shell.

### Same-origin parent/opener bridge

The `WebAppModule` local-file example also uses the same-origin parent/opener
bridge by assigning `window.ODV_BOOTSTRAP` and reopening the viewer without
`noopener` for that specific flow.

That path has two practical requirements:

- the viewer must remain same-origin with the host page, otherwise
  `window.parent` and `window.opener` bootstrap access is unavailable
- the host page CSP must still allow the script block: through `'unsafe-inline'`
  while it is inline, or through `'self'` once it is a static file

Allowing a cross-origin viewer in `frame-src` is not enough for that legacy
bridge flow.

## What the host page usually does not need

For the default `?sessionurl=` examples, the host page usually does not need
special `connect-src` entries for the bundle endpoint. The iframe navigates to
OpenDocViewer, and the viewer document performs the `sessionurl` fetch under
its own CSP.

Add host-side `connect-src` or `img-src` allowances only when the host page
itself starts fetching bundle data, source files, or preview images before the
iframe is loaded.

## Example policies

Example same-origin Razor Pages host policy shape while the pages contain inline
blocks (drop `'unsafe-inline'` from `script-src` once they are static files):

```text
Content-Security-Policy:
  default-src 'self';
  base-uri 'self';
  object-src 'none';
  frame-src 'self';
  script-src 'self' 'unsafe-inline';
  style-src 'self' 'unsafe-inline';
  img-src 'self' data:;
```

Example cross-origin Blazor host policy shape:

```text
Content-Security-Policy:
  default-src 'self';
  base-uri 'self';
  object-src 'none';
  frame-src 'self' https://viewer.example;
  script-src 'self';
  style-src 'self' 'unsafe-inline';
  img-src 'self' data:;
```

Treat those as starting points only. Tighten them per application and keep the
viewer deployment policy aligned with the current OpenDocViewer documentation.
