// FediProfile - Profile page functionality

// Derive the user base path from the current URL (e.g. "/john" -> "/john")
const basePath = window.location.pathname.replace(/\/$/, '');
let activeThemeName = '';

async function loadProfile() {
  try {
    const url = basePath + '?t=' + Date.now();
    const response = await fetch(url, {
      headers: { 'Accept': 'application/activity+json' }
    });

    if (!response.ok) throw new Error('Failed to fetch profile');
    
    const actor = await response.json();

    // Apply theme from _fediprofile extension
    applyTheme(actor._fediprofile?.theme);

    // Populate name and bio
    const nameEl = document.getElementById('profile-name');
    const bioEl = document.getElementById('profile-bio');
    
    if (nameEl) nameEl.textContent = actor.name || 'Profile';
    if (bioEl) bioEl.textContent = actor.summary || '';
    renderProfileTags(actor._fediprofile?.tags);

    // Populate avatar
    const avatarEl = document.getElementById('profile-avatar');
    const iconUrl = actor.icon?.url;
    if (avatarEl && iconUrl) {
      avatarEl.src = iconUrl;
      avatarEl.alt = (actor.name || 'Profile') + ' avatar';
      avatarEl.style.display = 'block';
    }

    // Update page title
    if (actor.name) document.title = actor.name + ' - FediProfile';

    // Render links from attachments
    renderLinks(actor.attachment || []);

    // Fetch and render badges
    await loadBadges();

    // Fetch and render recent posts
    await loadRecentPosts();

    // Apply optional theme-specific behavior after all sections are populated.
    initThemeEnhancements();
  } catch (error) {
    console.error(error);
    document.getElementById('profile-container').innerHTML = '<p>Error loading profile.</p>';
  }
}


function renderProfileTags(tags) {
  const bio = document.getElementById('profile-bio');
  if (!bio) return;
  bio.querySelector('.profile-tags')?.remove();
  if (!Array.isArray(tags) || tags.length === 0) return;

  const list = document.createElement('span');
  list.className = 'profile-tags';
  list.setAttribute('role', 'list');
  list.setAttribute('aria-label', 'Profile tags');
  tags.forEach(tag => {
    if (typeof tag !== 'string' || !tag) return;
    const item = document.createElement('span');
    item.setAttribute('role', 'listitem');
    const link = document.createElement('a');
    link.className = 'profile-tag';
    link.href = '/tags/#' + encodeURIComponent(tag);
    link.textContent = '#' + tag;
    item.appendChild(link);
    list.appendChild(item);
  });
  bio.appendChild(list);
}

function renderLinks(attachments) {
  const container = document.getElementById('profile-container');

  if (!attachments || attachments.length === 0) {
    container.innerHTML = '<p>No links yet.</p>';
    return;
  }

  let html = '<div class="links-container">';
  const categories = {};

  // Group by category
  attachments.forEach(link => {
    if (link == null || typeof link !== 'object') return;
    const cat = link.category || '';
    if (!categories[cat]) {
      categories[cat] = [];
    }
    categories[cat].push(link);
  });

  // Render by category — uncategorized first, then social, then rest alphanumerically
  const sortedEntries = Object.entries(categories).sort(([a], [b]) => {
    if (a === '') return -1;
    if (b === '') return 1;
    if (a.toLowerCase() === 'social' && b.toLowerCase() !== 'social') return -1;
    if (b.toLowerCase() === 'social' && a.toLowerCase() !== 'social') return 1;
    return a.localeCompare(b, undefined, { numeric: true });
  });

  // Generate tab bar for themes that support tabbed categories (hidden by default via CSS)
  const hasNamedCategories = sortedEntries.some(([cat]) => cat !== '');
  if (hasNamedCategories && sortedEntries.length > 1) {
    html += '<div class="category-tabs" role="tablist">';
    sortedEntries.forEach(([cat], idx) => {
      const label = cat || 'Links';
      html += `<button class="category-tab${idx === 0 ? ' active' : ''}" role="tab" aria-selected="${idx === 0}" data-tab="${idx}">${escapeHtml(label)}</button>`;
    });
    html += '</div>';
  }

  sortedEntries.forEach(([cat, catLinks], idx) => {
    const activeClass = idx === 0 ? ' active' : '';
    html += cat
      ? `<div class="category${activeClass}" data-tab-panel="${idx}"><h2>${escapeHtml(cat)}</h2>`
      : `<div class="category${activeClass}" data-tab-panel="${idx}">`;
    catLinks.forEach(link => {
      const url = link.href || '#';
      const iconUrl = link.icon?.url;
      html += `
        <a href="${escapeHtml(url)}" class="link-card" rel="me" data-type="${escapeHtml(link.type || 'link')}">
          ${iconUrl ? `<img src="${escapeHtml(iconUrl)}" alt="" class="link-icon" />` : ''}
          <div class="link-content">
            <strong>${escapeHtml(link.name)}${link.verified ? '<span class="verified-badge" title="Verified"><svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><path d="M9 12l2 2 4-4"/></svg></span>' : ''}</strong>
            ${link.description ? `<p>${escapeHtml(link.description)}</p>` : ''}
          </div>
          ${link.autoBoost ? '<span class="boost-badge" title="Boosted"><svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M17 1l4 4-4 4"/><path d="M3 11V9a4 4 0 0 1 4-4h14"/><path d="M7 23l-4-4 4-4"/><path d="M21 13v2a4 4 0 0 1-4 4H3"/></svg></span>' : ''}
        </a>
      `;
    });
    html += '</div>';
  });

  html += '</div>';
  container.innerHTML = html;

  // Initialize tab switching for themes that display the tab bar
  initCategoryTabs();
}

// Tab switching for category tabs (used by themes with tabbed layout like Cosmos)
function initCategoryTabs() {
  const tabBar = document.querySelector('.category-tabs');
  if (!tabBar) return;

  tabBar.querySelectorAll('.category-tab').forEach(tab => {
    tab.addEventListener('click', () => {
      const tabId = tab.dataset.tab;
      // Deactivate all tabs and panels
      tabBar.querySelectorAll('.category-tab').forEach(t => {
        t.classList.remove('active');
        t.setAttribute('aria-selected', 'false');
      });
      document.querySelectorAll('.category[data-tab-panel]').forEach(p => p.classList.remove('active'));
      // Activate selected tab and panel
      tab.classList.add('active');
      tab.setAttribute('aria-selected', 'true');
      const panel = document.querySelector(`.category[data-tab-panel="${tabId}"]`);
      if (panel) panel.classList.add('active');
    });
  });
}

async function loadBadges() {
  try {
    const url = basePath + '/badges?t=' + Date.now();
    const response = await fetch(url);
    if (!response.ok) return;

    const badges = await response.json();
    if (!badges || badges.length === 0) return;

    const { section, container } = ensureBadgesSection();
    if (!section || !container) return;

    let html = '';
    badges.forEach(badge => {
      const rawTitle = badge.title || 'Badge';
      const title = escapeHtml(rawTitle);
      const image = badge.image;
      const rawDescription = badge.description || '';
      const rawIssuedOn = badge.issuedOn || '';
      const description = rawDescription ? escapeHtml(rawDescription) : '';
      const issuedOn = rawIssuedOn ? escapeHtml(rawIssuedOn) : '';
      const noteId = badge.noteId || '';
      const badgeSummary = escapeHtml(buildBadgeSummary(rawTitle, rawDescription, rawIssuedOn, !!noteId));

      const imgHtml = image
        ? `<img src="${escapeHtml(image)}" alt="${title}" class="badge-image" />`
        : `<div class="badge-image badge-placeholder">\uD83C\uDFC5</div>`;

      const linkOpen = noteId
        ? `<a href="${escapeHtml(noteId)}" target="_blank" rel="noopener" class="badge-card" aria-label="${badgeSummary}" title="${badgeSummary}">`
        : `<div class="badge-card" tabindex="0" aria-label="${badgeSummary}" title="${badgeSummary}">`;
      const linkClose = noteId ? '</a>' : '</div>';

      html += `
        ${linkOpen}
          <span class="badge-media">
            ${imgHtml}
          </span>
          <span class="badge-sr-only">${badgeSummary}</span>
          <div class="badge-info" aria-hidden="true">
            <strong class="badge-title">${title}</strong>
            ${issuedOn ? `<span class="badge-date">Issued ${issuedOn}</span>` : ''}
            ${description ? `<p class="badge-description">${description}</p>` : ''}
            ${noteId ? '<span class="badge-link-hint">Open badge</span>' : ''}
          </div>
        ${linkClose}
      `;
    });

    container.innerHTML = html;
    section.style.display = '';
  } catch (err) {
    // Badges are optional — silently ignore errors
  }
}

function buildBadgeSummary(title, description, issuedOn, hasLink) {
  const parts = [title || 'Badge'];

  if (issuedOn) {
    parts.push('Issued ' + issuedOn);
  }

  if (description) {
    parts.push(description);
  }

  if (hasLink) {
    parts.push('Open badge');
  }

  return parts.join('. ');
}

function ensureBadgesSection() {
  let section = document.getElementById('badges-section');
  let container = document.getElementById('badges-container');

  if (section) {
    section.classList.add('badges-section');
  }

  if (container) {
    container.className = 'badges-container';
  }

  if (section && container) {
    return { section, container };
  }

  if (!section) {
    section = document.createElement('div');
    section.id = 'badges-section';
    section.className = 'badges-section';
    section.style.display = 'none';

    const heading = document.createElement('h2');
    heading.className = 'badges-heading';
    heading.textContent = 'Badges';
    section.appendChild(heading);
  }

  if (!container) {
    container = document.createElement('div');
    container.id = 'badges-container';
    container.className = 'badges-container';
    section.appendChild(container);
  }

  const recentPostsSection = document.getElementById('recent-posts-section');
  const profileContainer = document.getElementById('profile-container');

  if (recentPostsSection?.parentNode) {
    recentPostsSection.parentNode.insertBefore(section, recentPostsSection);
  } else if (profileContainer?.parentNode) {
    profileContainer.parentNode.insertBefore(section, profileContainer.nextSibling);
  } else {
    document.body.appendChild(section);
  }

  return { section, container };
}

function escapeHtml(text) {
  const div = document.createElement('div');
  div.textContent = text;
  return div.innerHTML;
}

function stripHtml(html) {
  const tmp = document.createElement('div');
  tmp.innerHTML = html;
  return tmp.textContent || tmp.innerText || '';
}

function extractFirstImageUrl(html, baseUrl) {
  if (!html) return '';

  const tmp = document.createElement('div');
  tmp.innerHTML = html;
  const img = tmp.querySelector('img[src]');
  if (!img) return '';

  const src = (img.getAttribute('src') || '').trim();
  if (!src) return '';

  try {
    const resolved = new URL(src, baseUrl || window.location.origin);
    if (resolved.protocol === 'http:' || resolved.protocol === 'https:') {
      return resolved.toString();
    }
  } catch {
    // Ignore invalid image URLs from remote content.
  }

  return '';
}

function firstMediaUrlFromCsv(value) {
  if (!value || typeof value !== 'string') return '';

  const first = value
    .split(',')
    .map(v => v.trim())
    .find(v => /^https?:\/\//i.test(v));

  return first || '';
}

function truncateText(text, maxLen) {
  if (text.length <= maxLen) return text;
  return text.substring(0, maxLen) + '...';
}

function getDomain(url) {
  try { return new URL(url).hostname; } catch { return ''; }
}

function faviconUrl(postUrl) {
  const domain = getDomain(postUrl);
  return domain ? `https://www.google.com/s2/favicons?domain=${encodeURIComponent(domain)}&sz=32` : '';
}

function githubActivityGroup(post) {
  try {
    const note = new URL(post.noteId);
    const source = new URL(post.url);
    const prefix = basePath + '/github/';
    if (note.origin !== window.location.origin || !note.pathname.startsWith(prefix) ||
        !/^[0-9a-f]{64}$/.test(note.pathname.slice(prefix.length)) ||
        source.protocol !== 'https:' || source.hostname.toLowerCase() !== 'github.com') return null;
    const parts = source.pathname.split('/').filter(Boolean);
    const date = new Date(post.publishedUtc);
    if (parts.length < 2 || !post.publishedUtc || Number.isNaN(date.getTime())) return null;
    return { repository: `${parts[0]}/${parts[1]}`, day: date.toDateString() };
  } catch {
    return null;
  }
}

async function loadRecentPosts() {
  try {
    const url = basePath + '/recent-posts?t=' + Date.now();
    const response = await fetch(url);
    if (!response.ok) return;

    const posts = await response.json();
    if (!posts || posts.length === 0) return;

    const section = document.getElementById('recent-posts-section');
    const container = document.getElementById('recent-posts-container');
    if (!section || !container) return;

    function renderPost(post, github) {
      const rawContent = post.content || '';
      const postUrl = post.url || '#';
      const date = formatRelativeDate(github ? post.publishedUtc : (post.boostedUtc || post.publishedUtc));
      const mediaUrl = firstMediaUrlFromCsv(post.mediaUrls) || (github ? '' : extractFirstImageUrl(rawContent, postUrl));

      // Clean HTML and truncate to 300 chars
      let cleanText = (github ? rawContent : stripHtml(rawContent)).trim();
      if (!cleanText) {
        const domain = getDomain(postUrl);
        cleanText = domain ? 'Recent post on ' + domain : 'Recent post';
      }
      const displayText = truncateText(cleanText, 300);

      // Favicon from the post URL domain
      const favicon = faviconUrl(postUrl);
      const faviconHtml = favicon ? `<img src="${escapeHtml(favicon)}" alt="" class="rp-favicon" width="16" height="16" />` : '';

      const mediaHtml = mediaUrl
        ? `<div class="rp-media-wrap"><img src="${escapeHtml(mediaUrl)}" alt="Recent post image" class="rp-media" loading="lazy" decoding="async" referrerpolicy="no-referrer" /></div>`
        : '';

      const contentBody = `${mediaHtml}<div class="rp-content">${escapeHtml(displayText)}</div>`;

      const summary = post.summary
        ? `<details class="rp-cw"><summary>${escapeHtml(post.summary)}</summary>${contentBody}</details>`
        : contentBody;

      return `
        <a href="${escapeHtml(postUrl)}" target="_blank" rel="noopener" class="rp-card${github ? ' rp-github' : ''}">
          <div class="rp-header">
            ${faviconHtml}
            <span class="rp-date">${escapeHtml(date)}</span>
          </div>
          <div class="rp-body">${summary}</div>
        </a>
      `;
    }

    let html = '';
    for (let i = 0; i < posts.length;) {
      const group = githubActivityGroup(posts[i]);
      let end = i + 1;
      if (group) {
        while (end < posts.length) {
          const next = githubActivityGroup(posts[end]);
          if (!next || next.repository !== group.repository || next.day !== group.day) break;
          end++;
        }
      }
      if (end - i > 1) {
        const cards = posts.slice(i, end).map(post => renderPost(post, true)).join('');
        html += `<details class="rp-group"><summary>${end - i} GitHub updates &middot; ${escapeHtml(group.repository)}</summary><div class="rp-group-items">${cards}</div></details>`;
      } else {
        html += renderPost(posts[i], !!group);
      }
      i = end;
    }

    container.innerHTML = html;
    section.style.display = '';
  } catch (err) {
    // Recent posts are optional — silently ignore errors
  }
}

function formatRelativeDate(isoString) {
  if (!isoString) return '';
  try {
    const date = new Date(/(?:Z|[+-]\d\d:\d\d)$/i.test(isoString) ? isoString : isoString + 'Z');
    if (Number.isNaN(date.getTime())) return '';
    const now = new Date();
    const diffMs = now - date;
    const diffMins = Math.floor(diffMs / 60000);
    if (diffMins < 1) return 'just now';
    if (diffMins < 60) return diffMins + 'm ago';
    const diffHours = Math.floor(diffMins / 60);
    if (diffHours < 24) return diffHours + 'h ago';
    const diffDays = Math.floor(diffHours / 24);
    if (diffDays < 30) return diffDays + 'd ago';
    return date.toLocaleDateString();
  } catch { return ''; }
}

// Apply theme CSS overlay from the actor's _fediprofile.theme setting
function applyTheme(themeName) {
  if (!themeName || themeName === 'theme.css') return;

  activeThemeName = themeName;

  const link = document.createElement('link');
  link.rel = 'stylesheet';
  link.href = '/assets/' + themeName;
  link.id = 'fediprofile-theme-override';
  document.head.appendChild(link);
}

function initThemeEnhancements() {
  if (activeThemeName === 'theme-snapgrid.css') {
    initSnapGridSectionTabs();
  }
}

function initSnapGridSectionTabs() {
  const mainCard = document.querySelector('main.card');
  if (!mainCard) return;

  const linksSection = document.getElementById('profile-container');
  const badgesSection = document.getElementById('badges-section');
  const recentPostsSection = document.getElementById('recent-posts-section');

  if (!linksSection) return;

  const sections = [
    { id: 'profile-container', label: 'Socials', el: linksSection, always: true },
    { id: 'badges-section', label: 'Badges', el: badgesSection, always: false },
    { id: 'recent-posts-section', label: 'Activity', el: recentPostsSection, always: false }
  ].filter(s => s.el && (s.always || s.el.style.display !== 'none'));

  if (sections.length <= 1) return;

  mainCard.classList.add('snapgrid-tabbed');

  let tabBar = document.getElementById('snapgrid-tabs');
  if (!tabBar) {
    tabBar = document.createElement('div');
    tabBar.id = 'snapgrid-tabs';
    tabBar.className = 'snapgrid-tabs';

    const subtitle = document.getElementById('profile-bio');
    if (subtitle?.parentNode) {
      subtitle.parentNode.insertBefore(tabBar, subtitle.nextSibling);
    } else {
      mainCard.prepend(tabBar);
    }
  }

  tabBar.innerHTML = '';

  const defaultId = sections.find(s => s.id === 'recent-posts-section')?.id ?? sections[0].id;

  sections.forEach(section => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'snapgrid-tab';
    btn.textContent = section.label;
    btn.dataset.target = section.id;
    tabBar.appendChild(btn);
  });

  const activate = (targetId) => {
    tabBar.querySelectorAll('.snapgrid-tab').forEach(tab => {
      const active = tab.dataset.target === targetId;
      tab.classList.toggle('active', active);
      tab.setAttribute('aria-selected', active ? 'true' : 'false');
    });

    sections.forEach(section => {
      if (!section.el) return;
      section.el.classList.toggle('snap-hidden', section.id !== targetId);
    });
  };

  tabBar.querySelectorAll('.snapgrid-tab').forEach(tab => {
    tab.addEventListener('click', () => activate(tab.dataset.target || defaultId));
  });

  activate(defaultId);
}

// Populate all fediverse handle elements
function populateFediHandle() {
  const username = window.location.pathname.replace(/^\/|\/$/g, '');
  const domain = window.location.host;
  const address = '@' + username + '@' + domain;
  document.querySelectorAll('[data-fedi-address]').forEach(el => {
    el.textContent = address;
  });
}

// Copy fedi address to clipboard
function initCopyButton() {
  document.querySelectorAll('.copy-fedi-btn').forEach(btn => {
    btn.addEventListener('click', () => {
      const address = document.querySelector('[data-fedi-address]')?.textContent;
      if (!address) return;
      navigator.clipboard.writeText(address).then(() => {
        btn.classList.add('copied');
        const svg = btn.querySelector('svg');
        const originalSvg = svg?.outerHTML;
        if (svg) svg.outerHTML = '<svg viewBox="0 0 24 24" width="' + svg.getAttribute('width') + '" height="' + svg.getAttribute('height') + '" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><polyline points="20 6 9 17 4 12"/></svg>';
        setTimeout(() => {
          btn.classList.remove('copied');
          const check = btn.querySelector('svg');
          if (check && originalSvg) check.outerHTML = originalSvg;
        }, 1500);
      });
    });
  });
}

// Initialize on page load
document.addEventListener('DOMContentLoaded', () => {
  loadProfile();
  populateFediHandle();
  initCopyButton();
  initShareButton();
  initQrButton();
});

// Share profile via Web Share API or clipboard fallback
function initShareButton() {
  const btn = document.getElementById('share-profile');
  if (!btn) return;
  btn.addEventListener('click', async () => {
    const url = window.location.href;
    const name = document.getElementById('profile-name')?.textContent || 'FediProfile';
    const shareData = {
      title: name,
      text: 'Check out ' + name + "'s profile",
      url: url
    };
    try {
      if (navigator.share) {
        await navigator.share(shareData);
      } else {
        await navigator.clipboard.writeText(url);
        const original = btn.innerHTML;
        btn.innerHTML = '<svg viewBox="0 0 24 24"><polyline points="20 6 9 17 4 12"/></svg> Copied!';
        setTimeout(() => { btn.innerHTML = original; }, 2000);
      }
    } catch (err) {
      if (err.name !== 'AbortError') {
        console.error('Share failed:', err);
      }
    }
  });
}

// Show QR code modal for sharing the profile
function initQrButton() {
  const btn = document.getElementById('qr-profile');
  const modal = document.getElementById('qr-modal');
  const closeBtn = document.getElementById('qr-close');
  const downloadBtn = document.getElementById('qr-download');
  if (!btn || !modal) return;

  let generated = false;

  btn.addEventListener('click', () => {
    if (!generated) {
      generateQr();
      generated = true;
    }
    modal.style.display = 'flex';
  });

  // Close on X button
  if (closeBtn) {
    closeBtn.addEventListener('click', () => {
      modal.style.display = 'none';
    });
  }

  // Close on overlay click
  modal.addEventListener('click', (e) => {
    if (e.target === modal) modal.style.display = 'none';
  });

  // Close on Escape
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && modal.style.display !== 'none') {
      modal.style.display = 'none';
    }
  });

  // Download QR code as PNG
  if (downloadBtn) {
    downloadBtn.addEventListener('click', () => {
      const img = document.querySelector('#qr-canvas img');
      if (!img) return;
      const a = document.createElement('a');
      a.href = img.src;
      const username = window.location.pathname.replace(/^\/|\/$/g, '') || 'profile';
      a.download = username + '-qr.png';
      document.body.appendChild(a);
      a.click();
      document.body.removeChild(a);
    });
  }
}

function generateQr() {
  const container = document.getElementById('qr-canvas');
  const urlEl = document.getElementById('qr-url');
  const url = window.location.href;

  if (urlEl) urlEl.textContent = url;

  if (typeof qrcode !== 'function') {
    container.textContent = 'QR library not loaded';
    return;
  }

  // Type 0 = auto-detect version, Error correction level L
  const qr = qrcode(0, 'M');
  qr.addData(url);
  qr.make();

  // Render to a data-URI image (cell size 6px, margin 4 cells)
  container.innerHTML = qr.createImgTag(6, 4);
}
