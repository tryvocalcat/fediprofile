const form = document.getElementById('tag-search');
const input = document.getElementById('tag-input');
const profileList = document.getElementById('profile-list');
const status = document.getElementById('search-status');
const count = document.getElementById('result-count');
const loadMoreButton = document.getElementById('load-more');
const pageSize = 30;
let currentTag = '';
let currentOffset = 0;
let requestController;

function normalizeTag(value) {
  return value.trim().replace(/^#/, '').normalize('NFC');
}

function showStatus(message, isError = false) {
  status.textContent = message;
  status.classList.toggle('is-error', isError);
  status.hidden = !message;
}

function profileInitial(name, slug) {
  const source = name?.trim() || slug;
  return Array.from(source)[0]?.toLocaleUpperCase() || '?';
}

function addProfiles(profiles) {
  const fragment = document.createDocumentFragment();
  for (const profile of profiles) {
    const item = document.createElement('li');
    const link = document.createElement('a');
    link.className = 'profile-result';
    link.href = profile.url;

    const avatar = document.createElement('span');
    avatar.className = 'profile-avatar';
    avatar.setAttribute('aria-hidden', 'true');
    const initial = profileInitial(profile.displayName, profile.slug);
    avatar.textContent = initial;
    if (profile.avatarUrl) {
      const image = document.createElement('img');
      image.className = 'profile-avatar-image';
      image.src = profile.avatarUrl;
      image.alt = '';
      image.loading = 'lazy';
      image.decoding = 'async';
      image.addEventListener('error', () => {
        image.remove();
        avatar.textContent = initial;
      }, { once: true });
      avatar.replaceChildren(image);
    }

    const copy = document.createElement('span');
    copy.className = 'profile-copy';
    const name = document.createElement('span');
    name.className = 'profile-name';
    name.textContent = profile.displayName || `@${profile.slug}`;
    const handle = document.createElement('span');
    handle.className = 'profile-handle';
    handle.textContent = `@${profile.slug}`;
    copy.append(name, handle);

    const arrow = document.createElement('span');
    arrow.className = 'profile-arrow';
    arrow.setAttribute('aria-hidden', 'true');
    arrow.textContent = '↗';

    link.append(avatar, copy, arrow);
    item.append(link);
    fragment.append(item);
  }
  profileList.append(fragment);
}

async function search(tag, { append = false } = {}) {
  if (requestController) requestController.abort();
  requestController = new AbortController();
  currentTag = normalizeTag(tag);

  if (!append) {
    currentOffset = 0;
    profileList.replaceChildren();
    count.textContent = '';
    loadMoreButton.hidden = true;
  }

  if (!currentTag) {
    showStatus('Choose a tag to find profiles.');
    return;
  }

  input.value = currentTag;
  showStatus(append ? 'Loading more profiles…' : `Looking for #${currentTag}…`);
  try {
    const url = `/api/tags/${encodeURIComponent(currentTag)}?offset=${currentOffset}`;
    const response = await fetch(url, { headers: { Accept: 'application/json' }, signal: requestController.signal });
    const result = await response.json();
    if (!response.ok)
      throw new Error(result.error || 'Could not search profiles. Try again.');

    if (currentTag !== result.tag) return;
    addProfiles(result.profiles);
    currentOffset = result.nextOffset ?? 0;
    loadMoreButton.hidden = !result.hasMore;
    const total = profileList.childElementCount;
    count.textContent = `${result.hasMore ? `${total}+` : total} ${total === 1 ? 'profile' : 'profiles'}`;
    showStatus(total === 0 ? `No public profiles found for #${result.tag} yet.` : '');
  } catch (error) {
    if (error.name === 'AbortError') return;
    showStatus(error.message || 'Could not search profiles. Try again.', true);
  }
}

form.addEventListener('submit', event => {
  event.preventDefault();
  const tag = normalizeTag(input.value);
  history.pushState(null, '', `${location.pathname}#${encodeURIComponent(tag)}`);
  search(tag);
});

loadMoreButton.addEventListener('click', () => search(currentTag, { append: true }));

window.addEventListener('hashchange', () => {
  let tag;
  try {
    tag = decodeURIComponent(location.hash.slice(1));
  } catch {
    tag = '';
  }
  search(tag);
});

let initialTag = '';
try {
  initialTag = decodeURIComponent(location.hash.slice(1));
} catch {
  showStatus('This tag contains invalid characters. Search for another tag.', true);
}
if (initialTag) search(initialTag);
