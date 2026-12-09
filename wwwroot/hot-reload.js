// Клиент hot reload: сервер отправляет через SSE список изменённых файлов,
// а браузер выбирает самый дешёвый способ применить каждое изменение.
(() => {
  // EventSource автоматически поддерживает постоянное соединение и переподключается
  // при кратковременном разрыве связи с сервером.
  const source = new EventSource('/hot-reload');

  let healthCheckInProgress = false;

  // Проверяет, относится ли изменённый HTML к открытой странице. Для адресов,
  // оканчивающихся на '/', также учитываются неявные index.html и index.htm.
  const isCurrentDocument = path => {
    const changedPath = new URL(path, location.origin).pathname.toLowerCase();
    const currentPath = location.pathname.toLowerCase();
    if (changedPath === currentPath) return true;
    if (!currentPath.endsWith('/')) return false;
    return changedPath === `${currentPath}index.html` || changedPath === `${currentPath}index.htm`;
  };

  // Приводит абсолютные и относительные URL к одному виду для сравнения.
  // Query string намеренно игнорируется: он может содержать версию или cache busting.
  const pathOf = url => new URL(url, location.href).pathname.toLowerCase();

  // Ищет изменённый JS среди обычных <script> и ресурсов, загруженных динамически.
  // JS нельзя безопасно заменить на лету, поэтому его изменение требует полной перезагрузки.
  const isLoadedScript = path => {
    const changedPath = pathOf(path);
    return [...document.scripts].some(script => script.src && pathOf(script.src) === changedPath)
      || performance.getEntriesByType('resource')
        .some(entry => entry.initiatorType === 'script' && pathOf(entry.name) === changedPath);
  };

  function* querySelectorAllDeep(selector, root = document) {
    yield* root.querySelectorAll(selector);

    for (const element of root.querySelectorAll("*")) {
      if (element.shadowRoot) {
        yield* querySelectorAllDeep(selector, element.shadowRoot);
      }
    }
  }

  function morphWithDSD(from, to, childrenOnly = false) {
    return morphdom(from, to, {
      childrenOnly: childrenOnly ||
        from.nodeType === Node.DOCUMENT_FRAGMENT_NODE,

      onBeforeElUpdated(fromEl, toEl) {
        // Preserve the source URL of dynamically loaded fragments.
        const src = fromEl.getAttribute("data-hot-reload-src");

        if (src !== null) {
          toEl.setAttribute("data-hot-reload-src", src);
        }

        // Morph Declarative Shadow DOM.
        const fromShadow = fromEl.shadowRoot;
        const toShadow = toEl.shadowRoot;

        if (fromShadow && toShadow) {
          morphWithDSD(fromShadow, toShadow);
        } else if (toShadow) {
          throw new Error("ShadowRoot structure changed");
        }

        return true;
      },

      onBeforeElChildrenUpdated(fromEl, toEl) {
        // Preserve dynamically loaded fragment content.
        if (fromEl.hasAttribute("data-hot-reload-src")) {
          return false;
        }

        return true;
      }
    });
  }

  async function reloadFragments(paths) {
    const changedPaths = new Set(paths.map(pathOf));

    const containers = document.querySelectorAll(
      "[data-hot-reload-src]"
    );

    for (const container of containers) {
      const src = container.dataset.hotReloadSrc;

      if (!src || !changedPaths.has(pathOf(src))) {
        continue;
      }

      try {
        const response = await fetch(src, {
          cache: "no-store",
          headers: {
            "X-HTML-Fragment": "true"
          }
        });

        if (!response.ok) {
          throw new Error(`HTTP ${response.status}`);
        }

        const contentType = response.headers.get("Content-Type");

        if (!contentType?.toLowerCase().startsWith("text/html")) {
          throw new Error(`Unexpected Content-Type: ${contentType}`);
        }

        const html = await response.text();

        // Проверяем, не произошла ли навигация
        // во время выполнения fetch.
        if (!container.isConnected ||
          container.dataset.hotReloadSrc !== src) {
          continue;
        }

        const next = Document.parseHTMLUnsafe(html);

        morphWithDSD(container, next.body, true);

        console.debug("Hot reload fragment:", src);

      } catch (error) {
        console.error(
          "Hot reload failed to update fragment",
          src,
          error
        );
      }
    }
  }

  function reloadStylesheets(paths) {
    const changedPaths = new Set(
      paths
        .filter(path => /\.css$/i.test(path))
        .map(pathOf)
    );

    if (changedPaths.size === 0) return;

    const timestamp = Date.now().toString();

    for (const link of querySelectorAllDeep('link[rel~="stylesheet"]')) {
      if (!changedPaths.has(pathOf(link.href))) {
        continue;
      }

      const refreshed = new URL(link.href);

      refreshed.searchParams.set("_hotReload", timestamp);

      link.href = refreshed.href;
    }
  }

  // При ошибке SSE проверяем сам сервер. Если health endpoint недоступен,
  // закрываем EventSource и тем самым прекращаем автоматические переподключения.
  // Если сервер работает, EventSource самостоятельно попробует подключиться снова.
  source.onerror = async () => {
    if (healthCheckInProgress || source.readyState === EventSource.CLOSED) return;
    healthCheckInProgress = true;

    try {
      const response = await fetch('/_hotreload/health', {
        cache: 'no-store',
        signal: AbortSignal.timeout(3000),
      });
      if (response.ok) return;
    } catch {
      // Ошибка сети и тайм-аут означают, что dev-сервер недоступен.
    } finally {
      healthCheckInProgress = false;
    }

    source.close();
    console.warn('Hot reload stopped: server is unavailable');
  };

  source.onmessage = async event => {
    // Формат сообщения: { reload: boolean, paths: string[] }.
    const change = JSON.parse(event.data);
    const paths = change.paths ?? [];

    // 1. JavaScript changes.  
    // Явная команда reload или изменение уже загруженного скрипта перезапускает страницу.
    if (change.reload || paths.some(path => /\.(?:m?js)$/i.test(path) && isLoadedScript(path))) {
      location.reload();
      return;
    }

    // 2. Main HTML document.
    // Обновлённый HTML загружается без кэша и переносится в текущий DOM через morphdom,
    // чтобы по возможности сохранить состояние страницы без полной перезагрузки.
    if (paths.some(path => /\.html?$/i.test(path) && isCurrentDocument(path))) {
      try {
        const response = await fetch(location.href, { cache: 'no-store' });

        if (!response.ok) {
          throw new Error(`HTTP ${response.status}`);
        }

        let newHtmlString = await response.text();

        // Парсим HTML с поддержкой Declarative Shadow DOM        
        const next = Document.parseHTMLUnsafe(newHtmlString);

        morphWithDSD(document.documentElement, next.documentElement);

      } catch (error) {
        console.error('Hot reload failed to update HTML', error);
        location.reload();
      }
    }

    // 3. HTML fragments.
    await reloadFragments(
      paths.filter(path => /\.html?$/i.test(path))
    );

    // CSS обновляется отдельно: новый query-параметр заставляет браузер скачать файл
    // повторно, а замена href применяет стили без перезагрузки документа.
    reloadStylesheets(paths);

  };
})();
