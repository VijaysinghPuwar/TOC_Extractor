const repo = 'VijaysinghPuwar/TOC_Extractor';
const releases = 'https://github.com/' + repo + '/releases';
const endpoint = 'https://api.github.com/repos/' + repo + '/releases/latest';
const versionPattern = /^(?:0|[1-9]\d{0,4})(?:\.(?:0|[1-9]\d{0,4})){2}$/;

export function newer(candidate, installed) {
  if (!versionPattern.test(candidate)) return false;
  const current = installed.split('.').map(Number);
  const parts = candidate.split('.').map(Number);
  const index = parts.findIndex((part, i) => part !== current[i]);
  return index >= 0 && parts[index] > current[index];
}

function zipUrl(version) {
  return releases + '/download/v' + version + '/TOC-Extractor-' + version + '-chrome-companion.zip';
}

export async function latestVersion() {
  // GitHub's public API allows CORS. No account, token, chapter data or
  // host permission is needed. Only accept the expected release and asset.
  const response = await fetch(endpoint, {
    credentials: 'omit', referrerPolicy: 'no-referrer', redirect: 'error',
    cache: 'no-store', signal: AbortSignal.timeout(10000),
  });
  if (!response.ok) throw new Error('GitHub request failed.');
  const release = await response.json();
  const version = release.tag_name?.slice(1);
  if (release.draft !== false || release.prerelease !== false ||
      !versionPattern.test(version) || release.tag_name !== 'v' + version ||
      !release.assets?.some(asset => asset.browser_download_url === zipUrl(version) &&
        asset.name === 'TOC-Extractor-' + version + '-chrome-companion.zip' &&
        asset.state === 'uploaded' && asset.size > 0)) {
    throw new Error('No matching extension ZIP.');
  }
  return version;
}

export async function setupUpdates() {
  const el = id => document.getElementById(id);
  const installed = chrome.runtime.getManifest().version;
  let label = 'v' + installed + ' · Updates';
  el('updates').onclick = () => {
    const open = el('updatePanel').hidden;
    el('reader').hidden = open;
    el('updatePanel').hidden = !open;
    el('updates').textContent = open ? 'Back to chapters' : label;
  };
  const {dailyCheck, lastCheck, availableVersion} = await chrome.storage.local.get(
    ['dailyCheck', 'lastCheck', 'availableVersion']);
  el('installed').textContent = 'Installed version ' + installed;
  el('daily').checked = !!dailyCheck;
  el('daily').onchange = () => chrome.storage.local.set({dailyCheck: el('daily').checked});
  el('releases').href = releases + '/latest';
  function display(version, checked = false) {
    const found = newer(version, installed);
    label = found ? 'Update available' : 'v' + installed + ' · Updates';
    if (el('updatePanel').hidden) el('updates').textContent = label;
    el('downloadUpdate').hidden = !found;
    el('downloadUpdate').removeAttribute('href');
    if (found) {
      el('downloadUpdate').href = zipUrl(version);
      el('downloadUpdate').textContent = 'Download v' + version + ' ZIP';
    }
    el('updateStatus').textContent = found ? 'Version ' + version + ' is available.'
      : checked ? 'You have the latest version.' : '';
  }
  async function check() {
    el('check').disabled = true;
    el('updateStatus').textContent = 'Checking GitHub…';
    try {
      const version = await latestVersion();
      await chrome.storage.local.set({availableVersion: version});
      display(version, true);
    } catch {
      await chrome.storage.local.remove('availableVersion');
      display();
      el('updateStatus').textContent = 'Could not verify the release. Try again later or open GitHub releases.';
    } finally {
      el('check').disabled = false;
    }
  }
  el('check').onclick = check;
  el('reload').onclick = async () => {
    try {
      const reply = await chrome.runtime.sendMessage({action: 'reload'});
      if (reply?.error) el('updateStatus').textContent = reply.error;
    } catch {
      el('updateStatus').textContent = 'Use Reload on the extension card at chrome://extensions.';
    }
  };
  display(availableVersion);
  // Reserve the check before fetching. Closing the popup must not turn
  // opening the next chapter into a new request to GitHub.
  if (dailyCheck && (!lastCheck || Date.now() - lastCheck > 86400000)) {
    await chrome.storage.local.set({lastCheck: Date.now()});
    await check();
  }
}
