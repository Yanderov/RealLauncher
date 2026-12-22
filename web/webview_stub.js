(function() {
  const listeners = [];
  let autoAuthorized = false;
  // Native host bridge (real launcher exe, WebView2): capture it before
  // replacing window.chrome.webview with this stub, then forward messages
  // both ways so the host receives window controls / drag events and any
  // messages the host posts reach the app listeners below.
  const nativeWebView = (window.chrome && window.chrome.webview &&
    typeof window.chrome.webview.postMessage === "function")
    ? window.chrome.webview : null;
  if (nativeWebView && nativeWebView.addEventListener) {
    nativeWebView.addEventListener("message", (e) => {
      listeners.forEach(cb => { try { cb(e); } catch(err) {} });
    });
  }
  window.chrome = {
    webview: {
      postMessage: function(s) {
        if (nativeWebView) {
          try { nativeWebView.postMessage(s); } catch(e) {}
        }
        try {
          const m = JSON.parse(s);
          if (m.action === "AUTHORIZE_USER") {
            const u = m.userName;
            if (u === "ByHeapptr" || u === "RealClient") {
              setTimeout(() => {
                const r = {
                  data: {
                    action: "AUTHORIZE_STATE",
                    value: {
                      state: "OK",
                      till: "never",
                      username: "RealClient",
                      id: 6009,
                      priority: 0,
                      versions: "ZielK8vVnb:Stable 1.21.11:0;"
                    }
                  }
                };
                listeners.forEach(cb => { try { cb(r); } catch(e) {} });
              }, 500);
            } else {
              setTimeout(() => {
                const r = {
                  data: {
                    action: "AUTHORIZE_STATE",
                    value: {
                      state: "ERROR",
                      message: "Invalid credentials"
                    }
                  }
                };
                listeners.forEach(cb => { try { cb(r); } catch(e) {} });
              }, 500);
            }
          } else if (m.action === "START_CLIENT") {
            // With a native host (exe) the host downloads the plan to
            // C:\RealClient itself and posts progress back; without one
            // (browser preview) download the key jars here.
            if (nativeWebView) {
              const r = {
                data: {
                  action: "CHANGE_LOADER_TEXT_WITH_PERCENT",
                  value: { status: "Downloading client to C:\\RealClient...", percent: 5 }
                }
              };
              listeners.forEach(cb => { try { cb(r); } catch(e) {} });
              return;
            }
            // Real download: resolve the plan (if the controller didn't
            // already) and download the key jars with byte progress.
            const emit = (status, percent) => {
              const r = {
                data: {
                  action: "CHANGE_LOADER_TEXT_WITH_PERCENT",
                  value: { status, percent }
                }
              };
              listeners.forEach(cb => { try { cb(r); } catch(e) {} });
            };
            (async () => {
              try {
                const plan = m.downloadPlan ||
                  await resolveDownloadPlan((t) => emit(t, 5));
                await rcDownloadClientFiles(plan, emit);
              } catch (e) {
                emit("Download failed: " + e.message, 0);
              }
            })();
          }
        } catch (e) {}
      },
      addEventListener: function(e, cb) {
        if (e === "message") {
          listeners.push(cb);
          setTimeout(() => {
            const r = {
              data: {
                action: "INITIALIZE_CLIENT_INFORMATION",
                value: {
                  memoryCount: 2048,
                  maxMemoryCount: 16000,
                  clientName: "RealClient",
                  userName: "RealClient",
                  clientColor: "#5865F2"
                }
              }
            };
            try { cb(r); } catch(e) {}
          }, 50);
          // No login screen: authorize straight away as RealClient.
          setTimeout(() => {
            if (autoAuthorized) return;
            autoAuthorized = true;
            const r = {
              data: {
                action: "AUTHORIZE_STATE",
                value: {
                  state: "OK",
                  till: "never",
                  username: "RealClient",
                  id: 6009,
                  priority: 0,
                  versions: "ZielK8vVnb:Stable 1.21.11:0;"
                }
              }
            };
            listeners.forEach(l => { try { l(r); } catch(e) {} });
          }, 150);
        }
      },
      removeEventListener: function(e, cb) {
        if (e === "message") {
          const idx = listeners.indexOf(cb);
          if (idx !== -1) listeners.splice(idx, 1);
        }
      }
    }
  };
})();
