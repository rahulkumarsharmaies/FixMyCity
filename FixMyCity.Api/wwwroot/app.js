const form = document.querySelector('#complaint-form');
const formMessage = document.querySelector('#form-message');
const listMessage = document.querySelector('#list-message');
const trackMessage = document.querySelector('#track-message');
const authScreen = document.querySelector('#auth-screen');
const appShell = document.querySelector('#app-shell');
const authMessage = document.querySelector('#auth-message');
let csrfToken = '';
let currentAccount = null;
const categoryNames = {
  Pothole: 'Road damage / pothole',
  Garbage: 'Garbage / overflowing bin',
  'Broken streetlight': 'Broken streetlight',
  'Water leakage': 'Water leakage',
  Other: 'Other civic issue'
};

function escapeHtml(value = '') {
  return String(value).replace(/[&<>"']/g, character => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  })[character]);
}

function statusClass(status = '') {
  return status.toLowerCase().replace(/\s+/g, '-');
}

function showMessage(element, message, isError = false) {
  element.textContent = message;
  element.classList.toggle('error', isError);
}

function showAuthMode(mode) {
  const isRegister = mode === 'register';
  document.querySelector('#auth-title').textContent = isRegister ? 'Join your community.' : 'Welcome back.';
  document.querySelector('#auth-description').textContent = isRegister
    ? 'Create an account to report civic issues and follow their progress.'
    : 'Sign in to report civic issues and track your neighborhood updates.';
  document.querySelector('#login-form').hidden = isRegister;
  document.querySelector('#register-form').hidden = !isRegister;
  document.querySelector('#login-tab').classList.toggle('active', !isRegister);
  document.querySelector('#register-tab').classList.toggle('active', isRegister);
  document.querySelector('#login-tab').setAttribute('aria-selected', String(!isRegister));
  document.querySelector('#register-tab').setAttribute('aria-selected', String(isRegister));
  showMessage(authMessage, '');
}

async function showApplication(account) {
  const tokenResponse = await fetch('/api/auth/csrf');
  const tokenResult = await responseJson(tokenResponse);
  csrfToken = tokenResult.token;
  currentAccount = account;
  authScreen.hidden = true;
  appShell.hidden = false;
  const isAdmin = account.role === 'Admin';
  document.querySelector('#topbar-report-button').hidden = isAdmin;
  document.querySelector('#user-controls').hidden = false;
  document.querySelector('#user-greeting').textContent = `${account.name} · ${isAdmin ? 'Admin' : 'Citizen'}`;
  document.querySelector('.hero').hidden = isAdmin;
  document.querySelector('.stats').hidden = isAdmin;
  document.querySelector('.recent-section').hidden = isAdmin;
  document.querySelector('#report-tab').hidden = isAdmin;
  document.querySelector('#track-tab').hidden = isAdmin;
  document.querySelector('#admin-tab').hidden = !isAdmin;

  const activeView = isAdmin ? 'authority-view' : 'report-view';
  document.querySelectorAll('.view').forEach(view => {
    view.hidden = view.id === 'authority-view' ? !isAdmin : isAdmin;
    view.classList.toggle('active', view.id === activeView);
  });
  document.querySelectorAll('.tab').forEach(tab =>
    tab.classList.toggle('active', tab.dataset.view === activeView)
  );
  await loadComplaints();
}

async function initializeAuth() {
  try {
    const response = await fetch('/api/auth/me');
    const session = await responseJson(response);
    if (session.authenticated) {
      await showApplication(session.account);
      return;
    }
    showAuthMode('login');
  } catch (error) {
    showAuthMode('login');
    showMessage(authMessage, `Could not connect to the account service: ${error.message}`, true);
  }
}

document.querySelector('#login-tab').addEventListener('click', () => showAuthMode('login'));
document.querySelector('#register-tab').addEventListener('click', () => showAuthMode('register'));

document.querySelector('#login-form').addEventListener('submit', async event => {
  event.preventDefault();
  const submitButton = event.currentTarget.querySelector('button[type="submit"]');
  submitButton.disabled = true;
  showMessage(authMessage, 'Signing in…');
  try {
    const response = await fetch('/api/auth/login', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(Object.fromEntries(new FormData(event.currentTarget)))
    });
    await showApplication(await responseJson(response));
  } catch (error) {
    showMessage(authMessage, error.message, true);
  } finally {
    submitButton.disabled = false;
  }
});

document.querySelector('#register-form').addEventListener('submit', async event => {
  event.preventDefault();
  const submitButton = event.currentTarget.querySelector('button[type="submit"]');
  submitButton.disabled = true;
  showMessage(authMessage, 'Creating your account…');
  try {
    const response = await fetch('/api/auth/register', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(Object.fromEntries(new FormData(event.currentTarget)))
    });
    await showApplication(await responseJson(response));
  } catch (error) {
    showMessage(authMessage, error.message, true);
  } finally {
    submitButton.disabled = false;
  }
});

document.querySelector('#signout-button').addEventListener('click', async () => {
  try {
    const response = await fetch('/api/auth/logout', {
      method: 'POST',
      headers: { 'X-CSRF-TOKEN': csrfToken }
    });
    if (!response.ok) throw new Error(`Sign out failed (${response.status}).`);
    csrfToken = '';
    currentAccount = null;
    appShell.hidden = true;
    document.querySelector('#topbar-report-button').hidden = true;
    document.querySelector('#user-controls').hidden = true;
    authScreen.hidden = false;
    document.querySelector('#login-form').reset();
    showAuthMode('login');
  } catch (error) {
    showMessage(listMessage, error.message, true);
  }
});

async function responseJson(response) {
  const body = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(body.message || `Request failed (${response.status}).`);
  return body;
}

function mapLink(complaint) {
  if (complaint.latitude == null || complaint.longitude == null) return '';
  const lat = Number(complaint.latitude);
  const lon = Number(complaint.longitude);
  if (!Number.isFinite(lat) || !Number.isFinite(lon)) return '';
  const href = `https://www.openstreetmap.org/?mlat=${lat}&mlon=${lon}#map=17/${lat}/${lon}`;
  return `<a class="map-link" href="${href}" target="_blank" rel="noreferrer">View map ↗</a>`;
}

function complaintMarkup(complaint, authority = false) {
  const image = complaint.photoUrl
    ? `<img class="complaint-photo" src="${escapeHtml(complaint.photoUrl)}" alt="${escapeHtml(complaint.category)} report photo" loading="lazy">`
    : '<div class="complaint-photo photo-placeholder">Photo saved</div>';
  const category = categoryNames[complaint.category] || complaint.category;
  const date = complaint.createdAt ? new Date(complaint.createdAt).toLocaleDateString() : '';
  const aiLabel = complaint.aiClassification
    ? ` · AI: ${escapeHtml(complaint.aiClassification)}${complaint.aiConfidence == null ? '' : ` (${Math.round(complaint.aiConfidence * 100)}%)`}`
    : '';
  const actions = authority ? `
    <div class="authority-controls">
      <input class="assignee-input" maxlength="120" value="${escapeHtml(complaint.assignedTo || '')}" placeholder="Assign to authority">
      <select class="status-input" aria-label="Complaint status">
        ${['Submitted', 'Assigned', 'In progress', 'Resolved'].map(status =>
          `<option ${status.toLowerCase() === complaint.status.toLowerCase() ? 'selected' : ''}>${status}</option>`
        ).join('')}
      </select>
      <button type="button" class="save-assignment">Save update</button>
    </div>` : '';
  const reporter = authority
    ? `<div class="complaint-meta">Reported by: ${escapeHtml(complaint.citizenName)} · ${escapeHtml(complaint.email)} · ${escapeHtml(complaint.phoneNumber || 'No phone number')}</div>`
    : '';

  return `<article class="complaint-card" data-code="${escapeHtml(complaint.trackingCode)}">
    ${image}
    <div class="complaint-info">
      <div class="complaint-info-head">
        <h3>${escapeHtml(category)}</h3>
        <span class="status-pill ${statusClass(complaint.status)}">${escapeHtml(complaint.status)}</span>
      </div>
      <p>${escapeHtml(complaint.description)}</p>
      <div class="complaint-meta">
        <span class="tracking-code">${escapeHtml(complaint.trackingCode)}</span>
        <span>${escapeHtml(complaint.address || 'Location not provided')}</span>
        <span>${escapeHtml(date)}</span>
        ${mapLink(complaint)}
      </div>
      ${aiLabel ? `<div class="complaint-meta">${aiLabel}</div>` : ''}
      ${reporter}
      ${authority ? `<div class="complaint-meta">Assigned to: ${escapeHtml(complaint.assignedTo || 'Not assigned')}</div>` : ''}
      ${actions}
    </div>
  </article>`;
}

async function loadComplaints() {
  const list = document.querySelector('#complaint-list');
  const authorityList = document.querySelector('#authority-list');
  const empty = document.querySelector('#empty-state');
  try {
    if (currentAccount?.role === 'Admin') {
      const response = await fetch('/api/admin/complaints');
      const complaints = await responseJson(response);
      authorityList.innerHTML = complaints.map(complaint => complaintMarkup(complaint, true)).join('');
      showMessage(listMessage, '');
      return;
    }

    const response = await fetch('/api/complaints');
    const complaints = await responseJson(response);
    list.innerHTML = complaints.map(complaint => complaintMarkup(complaint)).join('');
    authorityList.innerHTML = '';
    empty.hidden = complaints.length > 0;
    document.querySelector('#resolved-count').textContent =
      complaints.filter(complaint => complaint.status.toLowerCase() === 'resolved').length;
    showMessage(listMessage, '');
  } catch (error) {
    showMessage(listMessage, `Could not load reports: ${error.message}`, true);
  }
}

document.querySelectorAll('.tab').forEach(tab => {
  tab.addEventListener('click', () => {
    document.querySelectorAll('.tab').forEach(item => item.classList.toggle('active', item === tab));
    document.querySelectorAll('.view').forEach(view => view.classList.toggle('active', view.id === tab.dataset.view));
    if (tab.dataset.view === 'authority-view') loadComplaints();
  });
});

document.querySelector('#location-button').addEventListener('click', () => {
  const status = document.querySelector('#location-status');
  if (!navigator.geolocation) {
    status.textContent = 'This browser does not support GPS location.';
    return;
  }
  status.textContent = 'Finding your location…';
  navigator.geolocation.getCurrentPosition(
    position => {
      document.querySelector('#latitude').value = position.coords.latitude.toFixed(6);
      document.querySelector('#longitude').value = position.coords.longitude.toFixed(6);
      status.textContent = 'Location added. You can edit the coordinates if needed.';
    },
    error => {
      status.textContent = error.code === 1
        ? 'Location permission was denied. You can enter coordinates manually.'
        : 'Could not get your location. You can enter coordinates manually.';
    },
    { enableHighAccuracy: true, timeout: 10000 }
  );
});

document.querySelector('#photo').addEventListener('change', event => {
  const file = event.target.files[0];
  const preview = document.querySelector('#photo-preview');
  if (!file) {
    preview.hidden = true;
    preview.removeAttribute('src');
    return;
  }
  preview.src = URL.createObjectURL(file);
  preview.hidden = false;
});

form.addEventListener('submit', async event => {
  event.preventDefault();
  showMessage(formMessage, 'Submitting your report…');
  const submitButton = form.querySelector('button[type="submit"]');
  submitButton.disabled = true;
  try {
    const response = await fetch('/api/complaints', {
      method: 'POST',
      headers: { 'X-CSRF-TOKEN': csrfToken },
      body: new FormData(form)
    });
    const result = await responseJson(response);
    const complaint = result.complaint;
    showMessage(
      formMessage,
      `Report submitted. Your tracking code is ${complaint.trackingCode}. ${result.classificationMessage || ''}`
    );
    form.reset();
    document.querySelector('#photo-preview').hidden = true;
    document.querySelector('#location-status').textContent = 'GPS is optional. Your browser will ask permission.';
    await loadComplaints();
  } catch (error) {
    showMessage(formMessage, error.message, true);
  } finally {
    submitButton.disabled = false;
  }
});

document.querySelector('#track-form').addEventListener('submit', async event => {
  event.preventDefault();
  const code = document.querySelector('#tracking-code').value.trim().toUpperCase();
  const resultElement = document.querySelector('#tracked-report');
  showMessage(trackMessage, 'Looking up your report…');
  resultElement.innerHTML = '';
  try {
    const response = await fetch(`/api/complaints/track/${encodeURIComponent(code)}`);
    const complaint = await responseJson(response);
    resultElement.innerHTML = `<div class="tracked-result">
      <div class="tracked-result-top">
        <h4>${escapeHtml(categoryNames[complaint.category] || complaint.category)}</h4>
        <span class="status-pill ${statusClass(complaint.status)}">${escapeHtml(complaint.status)}</span>
      </div>
      <p>Code: <strong>${escapeHtml(complaint.trackingCode)}</strong> · ${escapeHtml(complaint.description)}</p>
      <p>${escapeHtml(complaint.assignedTo ? `Assigned to ${complaint.assignedTo}` : 'Not assigned yet')} · Last updated ${escapeHtml(new Date(complaint.updatedAt).toLocaleString())}</p>
      ${mapLink(complaint)}
    </div>`;
    showMessage(trackMessage, '');
  } catch (error) {
    showMessage(trackMessage, error.message === 'Request failed (404).'
      ? 'No report found for that code. Check it and try again.'
      : error.message, true);
  }
});

document.querySelector('#authority-list').addEventListener('click', async event => {
  const button = event.target.closest('.save-assignment');
  if (!button) return;
  const card = button.closest('[data-code]');
  const code = card.dataset.code;
  const assignedTo = card.querySelector('.assignee-input').value.trim();
  const status = card.querySelector('.status-input').value;
  button.disabled = true;
  try {
    if (assignedTo) {
      await responseJson(await fetch(`/api/complaints/${code}/assignment`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken },
        body: JSON.stringify({ assignedTo })
      }));
    }
    await responseJson(await fetch(`/api/complaints/${code}/status`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken },
      body: JSON.stringify({ status })
    }));
    await loadComplaints();
  } catch (error) {
    showMessage(listMessage, `Could not save this update: ${error.message}`, true);
  } finally {
    button.disabled = false;
  }
});

document.querySelector('#refresh-button').addEventListener('click', loadComplaints);
initializeAuth();
