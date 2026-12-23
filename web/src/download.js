// --- Minecraft 1.21.11 + Fabric download plan ---
// Resolves the full file list (Mojang client/libraries/assets, Fabric Loader,
// Fabric API from Modrinth, RealClient mod from GitHub Releases) and passes it
// to the host in the START_CLIENT payload as `downloadPlan`. The native host
// downloads every file in the plan to C:\RealClient and launches the game;
// without a native host (browser preview) the stub downloads the key jars
// directly (see rcDownloadClientFiles). See launcher/DOWNLOADS.md.

const RC_MC_VERSION = "1.21.11";
const RC_REALCLIENT_RELEASE_API =
  "https://api.github.com/repos/Yanderov/RealClient/releases/latest";

function rcMavenPath(name) {
  const p = name.split(":");
  const groupPath = p[0].replace(/\./g, "/");
  return `${groupPath}/${p[1]}/${p[2]}/${p[1]}-${p[2]}${p[3] ? "-" + p[3] : ""}.jar`;
}

function rcMavenDir(name) {
  const p = name.split(":");
  return `${p[0].replace(/\./g, "/")}/${p[1]}/${p[2]}`;
}

// Mojang library rules: last matching rule wins. Launcher context is Windows
// x86_64, no demo/availability features.
function rcRulesAllow(rules) {
  if (!rules) return true;
  let allow = false;
  for (const rule of rules) {
    let match = true;
    if (rule.os) {
      if (rule.os.name && rule.os.name !== "windows") match = false;
      if (rule.os.arch && rule.os.arch !== "x86_64") match = false;
    }
    if (rule.features && Object.keys(rule.features).length) match = false;
    if (match) allow = rule.action === "allow";
  }
  return allow;
}

async function resolveDownloadPlan(onProgress) {
  const done = (text) => {
    if (onProgress) onProgress(text);
  };
  const files = [];
  const seenPaths = new Set();
  const addFile = (file) => {
    if (seenPaths.has(file.path)) return;
    seenPaths.add(file.path);
    files.push(file);
  };

  // 1) Minecraft 1.21.11 (Mojang piston-meta)
  done(`Fetching Minecraft ${RC_MC_VERSION}...`);
  const manifest = await (
    await fetch("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json")
  ).json();
  const entry = manifest.versions.find((v) => v.id === RC_MC_VERSION);
  if (!entry) throw new Error(`Minecraft ${RC_MC_VERSION} not found in Mojang manifest`);
  const version = await (await fetch(entry.url)).json();

  addFile({
    kind: "version-json",
    url: entry.url,
    path: `versions/${RC_MC_VERSION}/${RC_MC_VERSION}.json`,
    size: 0,
    sha1: entry.sha1,
  });

  const client = version.downloads.client;
  addFile({
    kind: "client",
    url: client.url,
    path: `versions/${RC_MC_VERSION}/${RC_MC_VERSION}.jar`,
    size: client.size,
    sha1: client.sha1,
  });

  for (const lib of version.libraries) {
    if (lib.rules && !rcRulesAllow(lib.rules)) continue;
    const d = lib.downloads || {};
    if (d.artifact) {
      addFile({
        kind: "library",
        url: d.artifact.url,
        path: `libraries/${rcMavenPath(lib.name)}`,
        size: d.artifact.size,
        sha1: d.artifact.sha1,
      });
    } else if (d.classifiers) {
      const c = d.classifiers["natives-windows"] || d.classifiers.windows;
      if (c) {
        addFile({
          kind: "library",
          url: c.url,
          path: `libraries/${rcMavenDir(lib.name)}/${c.url.split("/").pop()}`,
          size: c.size,
          sha1: c.sha1,
        });
      }
    }
  }

  // 2) Fabric Loader (latest stable for this MC version) + its libraries
  done("Fetching Fabric Loader...");
  const loaderMeta = await (
    await fetch(`https://meta.fabricmc.net/v2/versions/loader/${RC_MC_VERSION}`)
  ).json();
  if (!Array.isArray(loaderMeta) || !loaderMeta.length)
    throw new Error(`No Fabric Loader for Minecraft ${RC_MC_VERSION}`);
  const loaderEntry = loaderMeta.find((e) => e.loader.stable) || loaderMeta[0];
  const loaderVersion = loaderEntry.loader.version;

  const loaderJarPath = `libraries/${rcMavenPath(loaderEntry.loader.maven)}`;
  const loaderJarUrl =
    "https://maven.fabricmc.net/" + rcMavenPath(loaderEntry.loader.maven);
  let loaderJarSize = 0;
  try {
    const head = await fetch(loaderJarUrl, { method: "HEAD" });
    loaderJarSize = Number(head.headers.get("content-length")) || 0;
  } catch (e) {}
  addFile({
    kind: "loader",
    url: loaderJarUrl,
    path: loaderJarPath,
    size: loaderJarSize,
  });

  const loaderLibs = [
    ...((loaderEntry.launcherMeta.libraries.common || [])),
    ...((loaderEntry.launcherMeta.libraries.client || [])),
  ];
  for (const lib of loaderLibs) {
    const mavenPath = rcMavenPath(lib.name);
    addFile({
      kind: "loader-library",
      url: (lib.url || "https://maven.fabricmc.net/") + mavenPath,
      path: `libraries/${mavenPath}`,
      size: lib.size || 0,
      sha1: lib.sha1,
      sha256: lib.sha256,
    });
  }

  // Intermediary mappings jar: not part of launcherMeta libraries, but the
  // loader needs its mappings/mappings.tiny on the classpath at runtime.
  const intermediaryVersion =
    loaderEntry.intermediary && loaderEntry.intermediary.version;
  if (intermediaryVersion) {
    addFile({
      kind: "loader-library",
      url: `https://maven.fabricmc.net/net/fabricmc/intermediary/${intermediaryVersion}/intermediary-${intermediaryVersion}.jar`,
      path: `libraries/net/fabricmc/intermediary/${intermediaryVersion}/intermediary-${intermediaryVersion}.jar`,
      size: 0,
    });
  }

  // 3) Fabric API for 1.21.11 (Modrinth, latest compatible)
  done("Fetching Fabric API...");
  const fabricApiVersions = await (
    await fetch(
      "https://api.modrinth.com/v2/project/fabric-api/version" +
        `?game_versions=${encodeURIComponent(JSON.stringify([RC_MC_VERSION]))}` +
        `&loaders=${encodeURIComponent(JSON.stringify(["fabric"]))}`,
      { headers: { "User-Agent": "RealClient-Launcher/1.0" } }
    )
  ).json();
  if (!Array.isArray(fabricApiVersions) || !fabricApiVersions.length)
    throw new Error(`No Fabric API for Minecraft ${RC_MC_VERSION} on Modrinth`);
  const fabricApi = fabricApiVersions[0];
  const fabricApiFile = fabricApi.files[0];
  addFile({
    kind: "fabric-api",
    url: fabricApiFile.url,
    path: `mods/${fabricApiFile.filename}`,
    size: fabricApiFile.size,
    sha1: fabricApiFile.hashes && fabricApiFile.hashes.sha1,
    sha256: fabricApiFile.hashes && fabricApiFile.hashes.sha256,
  });

  // 4) RealClient mod (latest GitHub Release)
  done("Fetching RealClient mod (GitHub)...");
  // no-store: WebView2's HTTP cache served a stale releases/latest response right
  // after a new release was published, so the launcher kept downloading the old mod.
  const release = await (
    await fetch(RC_REALCLIENT_RELEASE_API, { cache: "no-store" })
  ).json();
  const modAsset =
    (release.assets || []).find((a) => a.name.endsWith(".jar")) ||
    (release.assets || [])[0];
  if (!modAsset) throw new Error("No jar asset in latest RealClient release");
  addFile({
    kind: "mod",
    url: modAsset.browser_download_url,
    path: `mods/${modAsset.name}`,
    size: modAsset.size,
    sha256: modAsset.digest ? modAsset.digest.replace(/^sha256:/, "") : undefined,
  });

  // 5) Assets index (objects are downloaded by the host from the same index)
  done("Fetching assets index...");
  addFile({
    kind: "asset-index",
    url: version.assetIndex.url,
    path: `assets/indexes/${version.assetIndex.id}.json`,
    size: version.assetIndex.size,
    sha1: version.assetIndex.sha1,
  });
  const assetIndex = await (await fetch(version.assetIndex.url)).json();
  for (const obj of Object.values(assetIndex.objects)) {
    addFile({
      kind: "asset",
      url: `https://resources.download.minecraft.net/${obj.hash.slice(0, 2)}/${obj.hash}`,
      path: `assets/objects/${obj.hash.slice(0, 2)}/${obj.hash}`,
      size: obj.size,
      sha1: obj.hash,
    });
  }

  const totalSize = files.reduce((sum, f) => sum + (f.size || 0), 0);
  done(`Download plan ready: ${files.length} files`);
  return {
    gameVersion: RC_MC_VERSION,
    loaderVersion,
    intermediaryVersion: loaderEntry.intermediary && loaderEntry.intermediary.version,
    fabricApiVersion: fabricApi.version_number,
    mod: {
      tag: release.tag_name,
      name: modAsset.name,
      url: modAsset.browser_download_url,
      size: modAsset.size,
    },
    files,
    totalSize,
  };
}

// Downloads the key jars (client, Fabric Loader + its libraries, Fabric API,
// RealClient mod) with real byte progress. Files whose CDN does not allow
// CORS fetch (GitHub release assets) fall back to a direct browser download.
async function rcDownloadClientFiles(plan, emit) {
  const kinds = ["client", "loader", "loader-library", "fabric-api", "mod"];
  const selected = plan.files.filter((f) => kinds.includes(f.kind));
  const total = selected.reduce((sum, f) => sum + (f.size || 0), 0) || 1;
  let downloaded = 0;

  const saveViaAnchor = (href, filename) => {
    const a = document.createElement("a");
    a.href = href;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
  };

  const phaseNames = {
    client: "client",
    loader: "libraries",
    "loader-library": "libraries",
    "fabric-api": "Fabric API",
    mod: "RealClient mod",
  };
  for (const file of selected) {
    const filename = file.path.split("/").pop();
    const phase = phaseNames[file.kind] || "libraries";
    emit(`Downloading ${phase}...`, 10 + Math.round((90 * downloaded) / total));
    let bytes = 0;
    try {
      const resp = await fetch(file.url);
      if (!resp.ok) throw new Error("HTTP " + resp.status);
      if (resp.body && resp.body.getReader) {
        const reader = resp.body.getReader();
        const chunks = [];
        let lastPct = -1;
        while (true) {
          const { done: readDone, value } = await reader.read();
          if (readDone) break;
          chunks.push(value);
          bytes += value.byteLength;
          const pct = 10 + Math.round((90 * (downloaded + bytes)) / total);
          if (pct !== lastPct) {
            lastPct = pct;
            emit(`Downloading ${phase}...`, pct);
          }
        }
        const blobUrl = URL.createObjectURL(new Blob(chunks));
        saveViaAnchor(blobUrl, filename);
        setTimeout(() => URL.revokeObjectURL(blobUrl), 10000);
      } else {
        const blob = await resp.blob();
        bytes = blob.size;
        saveViaAnchor(URL.createObjectURL(blob), filename);
      }
    } catch (e) {
      // No CORS on the file host (e.g. GitHub release CDN): let the browser
      // download manager fetch the file directly by URL.
      saveViaAnchor(file.url, filename);
      bytes = file.size || 0;
    }
    downloaded += bytes || file.size || 0;
    emit(
      `Downloading ${phase}...`,
      10 + Math.round((90 * Math.min(downloaded, total)) / total)
    );
  }
  emit("Download complete.", 100);
}

// Exposed for debugging / future host bridges.
window.resolveDownloadPlan = resolveDownloadPlan;
window.rcDownloadClientFiles = rcDownloadClientFiles;
