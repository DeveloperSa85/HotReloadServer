# HotReloadServer

HotReloadServer is a small development-time static web server with automatic browser updates. It watches a directory, serves its files, injects a hot-reload client into full HTML documents, and publishes file changes to connected browsers over Server-Sent Events (SSE).

## Requirements

- .NET 11 SDK
- A browser with `EventSource`, `Document.parseHTMLUnsafe`, and Declarative Shadow DOM support

## Quick start

Run the server from the project directory and specify the directory to serve:

```powershell
dotnet run -- --HotReload:RootPath D:\path\to\site
```

Then open <http://localhost:5030>. The default document middleware serves files such as `index.html` automatically.

Relative root paths are resolved from the current working directory:

```powershell
dotnet run -- --HotReload:RootPath .\example-site
```

The server listens on `http://localhost:5030` by default. Override the address with standard ASP.NET Core configuration, for example:

```powershell
dotnet run -- --urls http://localhost:8080 --HotReload:RootPath .\example-site
```

## Configuration

Settings use the `HotReload` configuration section:

```json
{
  "HotReload": {
    "RootPath": "./public",
    "IncludeSubdirectories": true,
    "DebounceMilliseconds": 100,
    "Extensions": [".html", ".htm", ".css", ".js", ".mjs"]
  }
}
```

| Setting | Default | Description |
| --- | --- | --- |
| `RootPath` | `.` | Directory to serve and watch. The resolved directory must exist. |
| `IncludeSubdirectories` | `true` | Watch nested directories as well as the root. |
| `DebounceMilliseconds` | `100` | Wait time after the latest file-system event before publishing a batch. Must be zero or greater. |
| `Extensions` | `.html`, `.htm`, `.css`, `.js`, `.mjs` | File extensions to watch. Values may be written with or without a leading dot. An empty list watches all files. |

Configuration follows normal ASP.NET Core precedence. Individual values can therefore be supplied through command-line arguments or environment variables:

```powershell
dotnet run -- --HotReload:RootPath .\public --HotReload:DebounceMilliseconds 250
```

```powershell
$env:HotReload__RootPath = '.\public'
dotnet run
```

### External configuration file

Use `--config` to load a JSON file outside the application directory:

```powershell
dotnet run -- --config D:\sites\demo\hotreload.json
```

When an external configuration file is used, a relative `HotReload:RootPath` is resolved from that file's directory. Without `--config`, it is resolved from the process's current working directory. The external file is reloaded when it changes, although options already consumed by the running file watcher take effect only after restarting the server. Command-line arguments retain the highest precedence.

## Reload behavior

For every normal HTML response containing a closing `</body>` tag, the server injects the bundled `morphdom` library and hot-reload client immediately before that tag.

When watched files change:

- Current-page `.html` and `.htm` changes are fetched without cache and merged into the existing DOM with `morphdom`. This preserves browser state where possible and supports existing Declarative Shadow DOM roots.
- HTML fragments referenced by `data-hot-reload-src` are re-fetched and morphed independently when their source file changes.
- Loaded `.css` files, including stylesheets found in Shadow DOM, receive a cache-busting query parameter and are replaced without reloading the page.
- Loaded `.js` and `.mjs` files trigger a full page reload.
- Changes to watched files that are not used by the current page are reported but require no browser action.
- A file-watcher buffer overflow triggers a full page reload because individual changes may have been lost.

Rename events include both the old and new paths. Bursts of changes are deduplicated and published as one batch after the configured debounce interval.

### Reloadable HTML fragments

Add `data-hot-reload-src` to a container whose content is loaded from a separate HTML resource:

```html
<section data-hot-reload-src="/fragments/profile.html">
  <!-- Content loaded from /fragments/profile.html -->
</section>
```

When `/fragments/profile.html` changes, the client fetches that URL without cache and sends the following request header:

```http
X-HTML-Fragment: true
```

The response must be successful and have a `Content-Type` beginning with `text/html`. Its `<body>` children are then morphed into the container. The container itself is retained.

Fragment containers are also protected while the main document is being morphed: their `data-hot-reload-src` attribute and dynamically loaded children are preserved. This prevents a main-page update from replacing fragment state with the original placeholder markup. If the source attribute changes or the container is removed while its request is in progress, the stale response is ignored.

Fragment update failures are logged in the browser console and do not force a full page reload. The `data-hot-reload-src` URL must resolve to the same root-relative path that the server reports for the changed file; query strings are ignored when paths are compared.

The client expects a global `querySelectorAllDeep(selector)` helper when refreshing stylesheets so it can discover matching `<link rel="stylesheet">` elements across the document and Shadow DOM trees.

### Bundled morphdom patch

The bundled `wwwroot/morphdom-umd.js` differs from the upstream distribution. Its `DocumentFragment` handling includes an additional `childrenOnly` guard (currently line 338):

```js
} else if (toNode.nodeType === DOCUMENT_FRAGMENT_NODE$1 && options.childrenOnly !== true) {
  toNode = toNode.firstElementChild;
}
```

Without `options.childrenOnly !== true`, morphdom replaces a `DocumentFragment` target with only its first element before morphing. The guard keeps the complete fragment when `childrenOnly` is enabled, which is required when `morphWithDSD` recursively morphs Shadow DOM roots (including those encountered during fragment updates). This is a local workaround for [morphdom issue #294](https://github.com/patrick-steele-idem/morphdom/issues/294) and must be preserved when updating or replacing the bundled morphdom file.

## HTTP endpoints

| Endpoint | Purpose |
| --- | --- |
| `/` and other file paths | Static content from `HotReload:RootPath`, with cache disabled. |
| `/hot-reload` | Long-lived SSE stream used by the browser client. |
| `/_hotreload/hot-reload.js` | Browser hot-reload client. |
| `/_hotreload/morphdom-umd.js` | DOM morphing library used by the client. |
| `/_hotreload/health` | Health probe used to distinguish a temporary SSE interruption from a stopped server. |

Requests for hot-reload endpoints, `HEAD` requests, and requests containing `X-HTML-Fragment: true` bypass HTML injection. The fragment header is useful for partial HTML responses that must not receive the client scripts.

## Notes

- This server is intended for local development, not production hosting.
- HTML injection buffers each eligible response before sending it to the browser.
- Only responses whose content type begins with `text/html` and whose body contains `</body>` receive the client scripts.
- If the server becomes unavailable, the client closes its SSE connection after a failed health check and stops reconnecting. Refresh the page after restarting the server.

## Build

```powershell
dotnet build
```
