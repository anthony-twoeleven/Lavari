'use strict';

const $ = id => document.getElementById(id);
const API_ORIGIN = LavariExtensionCore.originFor(LavariExtensionConfig.apiOrigin);
const LEGACY_DEFAULT_PROMPT = 'Extract the active displayed price and all currently selected product options (size, colour, material, finish, frame, fabric, and similar choices) as separate custom attributes with their visible labels and selected values.';
const fields = ['client-search', 'job-search', 'prompt', 'title', 'source',
  'description', 'room', 'sku', 'attributes', 'requirements', 'quantity', 'unit', 'currency', 'cost', 'rrp', 'sell', 'image-urls', 'notes'];
const defaults = { prompt: '', sku: '', quantity: '1', unit: 'ea', currency: 'AUD', cost: '0.00', rrp: '0.00', sell: '0.00' };
let state = { session: '', clients: [], jobs: [], clientId: '', jobId: '', pendingSave: false };
let session = null;
let integrationStatus = null;
let capturedPageText = '';
let busy = false;
let initialized = false;
let saveChain = Promise.resolve();
let attributes = [];

function attributeKey(label) {
  const key = label.trim().toLowerCase().replace(/[^a-z0-9_-]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 80).replace(/-+$/g, '');
  return key || 'attribute';
}

function attributeValues() {
  return attributes.map(attribute => ({ ...attribute }));
}

function renderAttributeSummary() {
  const summary = $('attribute-summary');
  summary.replaceChildren();
  if (!attributes.length) {
    const empty = document.createElement('span');
    empty.textContent = 'No product or custom fields have been added.';
    summary.append(empty);
    return;
  }
  for (const group of [...new Set(attributes.map(attribute => attribute.group))]) {
    const heading = document.createElement('strong');
    heading.textContent = group;
    summary.append(heading);
    for (const attribute of attributes.filter(item => item.group === group)) {
      const item = document.createElement('span');
      item.textContent = `${attribute.label || 'Untitled field'}: ${attribute.value}` +
        `${attribute.unit ? ` ${attribute.unit}` : ''} (${attribute.valueType})`;
      summary.append(item);
    }
  }
}

function setAttributes(values) {
  const container = $('attributes');
  container.replaceChildren();
  const supplied = Array.isArray(values) ? values : [];
  const legacySku = supplied.find(value =>
    typeof value?.key === 'string' && value.key.toLowerCase() === 'sku');
  if (legacySku && !$('sku').value.trim() && typeof legacySku.value === 'string') {
    $('sku').value = legacySku.value.slice(0, 100);
  }
  attributes = supplied.filter(value =>
    typeof value?.key !== 'string' || value.key.toLowerCase() !== 'sku').slice(0, 25).map((value, index) => {
    const label = typeof value?.label === 'string' ? value.label.slice(0, 100) : '';
    return {
      key: typeof value?.key === 'string' && /^[a-z0-9][a-z0-9_-]{0,79}$/i.test(value.key)
        ? value.key : attributeKey(label || `attribute-${index + 1}`),
      label,
      value: typeof value?.value === 'string' ? value.value.slice(0, 500) : '',
      valueType: ['text', 'number', 'url', 'date'].includes(value?.valueType) ? value.valueType : 'text',
      unit: typeof value?.unit === 'string' ? value.unit.slice(0, 40) : '',
      group: value?.group === 'Selected options & custom fields'
        ? 'Selected options & custom fields' : 'Product attributes'
    };
  }).sort((left, right) => left.group === right.group ? 0 :
    left.group === 'Product attributes' ? -1 : 1);

  let currentGroup = null;
  for (const attribute of attributes) {
    if (attribute.group !== currentGroup) {
      currentGroup = attribute.group;
      const heading = document.createElement('h3');
      heading.className = 'attribute-group-heading';
      heading.textContent = currentGroup;
      container.append(heading);
    }
    const row = document.createElement('div');
    row.className = 'attribute-row';
    const makeInput = (labelText, property, type = 'text') => {
      const label = document.createElement('label');
      label.textContent = labelText;
      const input = document.createElement('input');
      input.type = type;
      input.value = attribute[property];
      input.maxLength = property === 'value' ? 500 : property === 'unit' ? 40 : 100;
      input.addEventListener('input', () => {
        attribute[property] = input.value;
        if (property === 'label') attribute.key = attributeKey(input.value);
      });
      label.append(input);
      row.append(label);
      return input;
    };

    makeInput('Attribute label', 'label');
    const valueInput = makeInput('Value', 'value');
    valueInput.type = attribute.valueType === 'number' ? 'number' :
      attribute.valueType === 'url' ? 'url' : attribute.valueType === 'date' ? 'date' : 'text';
    if (valueInput.type === 'number') valueInput.step = 'any';
    const typeLabel = document.createElement('label');
    typeLabel.textContent = 'Value type';
    const typeSelect = document.createElement('select');
    for (const [value, text] of [['text', 'Text'], ['number', 'Number'], ['url', 'URL'], ['date', 'Date']]) {
      const option = document.createElement('option');
      option.value = value;
      option.textContent = text;
      typeSelect.append(option);
    }
    typeSelect.value = attribute.valueType;
    typeSelect.addEventListener('change', () => {
      attribute.valueType = typeSelect.value;
      valueInput.type = attribute.valueType === 'number' ? 'number' :
        attribute.valueType === 'url' ? 'url' : attribute.valueType === 'date' ? 'date' : 'text';
    });
    typeLabel.append(typeSelect);
    row.append(typeLabel);
    makeInput('Unit (optional)', 'unit');
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'secondary';
    remove.textContent = 'Remove';
    remove.addEventListener('click', () => {
      attributes = attributes.filter(item => item !== attribute);
      setAttributes(attributes);
      updateButtons();
      persist().catch(() => message('The draft could not be preserved in this browser session.', true));
    });
    row.append(remove);
    container.append(row);
  }
  renderAttributeSummary();
}

function setFieldValue(id, value) {
  if (id === 'attributes') {
    if (Array.isArray(value)) {
      setAttributes(value);
    } else if (typeof value === 'string' && value.trim()) {
      setAttributes(LavariExtensionCore.parseAttributes(value).map(attribute => ({
        ...attribute, valueType: 'text'
      })));
    } else {
      setAttributes([]);
    }
  }
  else $(id).value = value ?? '';
}

function fieldValue(id) {
  return id === 'attributes' ? attributeValues() : $(id).value;
}

function lineItemAttributes() {
  const seen = new Set();
  return attributes.filter(attribute =>
    attribute.key.toLowerCase() !== 'sku' && (attribute.label.trim() || attribute.value.trim())).map(attribute => {
    const label = attribute.label.trim();
    const key = /^[a-z0-9][a-z0-9_-]{0,79}$/i.test(attribute.key)
      ? attribute.key : attributeKey(label);
    const value = attribute.value.trim();
    if (!label || !value || seen.has(key)) throw new Error('Each attribute needs a unique label and value.');
    seen.add(key);
    return { key, label, value, valueType: attribute.valueType, unit: attribute.unit.trim() || null };
  });
}

function message(text, isError = false) {
  $('error').hidden = !isError;
  $('error').textContent = isError ? text : '';
  $('status').textContent = isError ? '' : text;
}

function can(module, level) {
  return session && (session.isFullAccess || (session.effectivePermissions?.[module] ?? 0) >= level);
}

function renderSelect(id, items, selected, placeholder) {
  const element = $(id);
  element.replaceChildren(new Option(placeholder, ''));
  for (const item of items) element.add(new Option(item.name, item.id));
  element.value = selected;
}

function updateButtons() {
  const authenticated = Boolean(session);
  $('login-gate').hidden = authenticated;
  $('workspace').hidden = !authenticated;
  $('open-window').hidden = !authenticated;
  $('connect').disabled = busy || !initialized;
  const allowed = can('clients', 1) && can('jobs', 2) && can('job_line_items', 2);
  const canExtract = Boolean(integrationStatus?.geminiExtractionReady && can('llm_administration', 1));
  $('prompt').disabled = busy || !canExtract;
  $('image-urls').disabled = busy || !can('image_library', 2);
  $('save').disabled = busy || !initialized || !allowed || !state.clientId || !state.jobId ||
    !$('title').value.trim() || !$('line-form').checkValidity() || state.pendingSave;
  $('manage-attributes').disabled = busy || !initialized;
  $('add-attribute').disabled = busy || attributes.length >= 25;
  const canProcess = can('supplier_capture', 2) && Boolean(state.jobId) &&
    Boolean($('source').value.trim()) && Boolean(capturedPageText);
  $('analyze-local').disabled = busy || !canProcess;
  $('analyze-gemini').disabled = busy || !canProcess || !canExtract;
  $('uncertain').hidden = !state.pendingSave;
  for (const id of ['connect', 'find-clients', 'find-jobs', 'discard']) $(id).disabled = busy || !initialized;
}

function snapshot() {
  return { ...state, values: Object.fromEntries(fields.map(id => [id, fieldValue(id)])) };
}

function persist() {
  const value = snapshot();
  saveChain = saveChain.then(
    () => chrome.storage.session.set({ draft: value }),
    () => chrome.storage.session.set({ draft: value }));
  return saveChain;
}

async function setBusy(value) {
  busy = value;
  updateButtons();
}

class ApiFailure extends Error {
  constructor(status, text) { super(text); this.status = status; }
}

// Runs in the browser's isolated world on the already signed-in Lavari tab.
async function callOnApp(expectedOrigin, path, method, body, editingSession) {
  if (location.origin !== expectedOrigin || !path.startsWith('/api/') || new URL(path, location.origin).origin !== expectedOrigin) {
    throw new Error('The Lavari tab changed. Reconnect and try again.');
  }
  const headers = { Accept: 'application/json', 'X-Editing-Session': editingSession };
  if (method !== 'GET') {
    const csrfResponse = await fetch('/api/auth/antiforgery', { credentials: 'same-origin', redirect: 'error' });
    if (!csrfResponse.ok) return { status: csrfResponse.status, body: null };
    const csrf = await csrfResponse.json();
    headers['X-CSRF-TOKEN'] = csrf.token;
    headers['Content-Type'] = 'application/json';
  }
  const response = await fetch(path, {
    method, headers, credentials: 'same-origin', redirect: 'error',
    body: method === 'GET' ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let result = null;
  if (text) {
    try { result = JSON.parse(text); }
    catch { return { status: response.status, malformed: true }; }
  }
  return { status: response.status, body: result };
}

async function appTab() {
  const tabs = await chrome.tabs.query({});
  const tab = tabs.find(item => {
    if (!item.url || !item.id) return false;
    try { return new URL(item.url).origin === API_ORIGIN; } catch { return false; }
  });
  if (!tab) throw new Error('Open Lavari in this browser profile and sign in before continuing.');
  return tab.id;
}

async function api(path, method = 'GET', body = null) {
  const tabId = await appTab();
  const results = await chrome.scripting.executeScript({
    target: { tabId }, func: callOnApp, args: [API_ORIGIN, path, method, body, state.session]
  });
  const result = results[0]?.result;
  if (!result) throw new Error('Could not contact the Lavari tab. Reconnect and try again.');
  if (result.status < 200 || result.status >= 300) {
    if (result.status === 401) {
      session = null;
      $('identity').textContent = '';
      updateButtons();
    }
    const error = result.body;
    const detail = error?.message ? `${error.message}${error.possibleCause ? ` ${error.possibleCause}` : ''}${error.correlationId ? ` Reference: ${error.correlationId}` : ''}` :
      result.status === 401 ? 'Your Lavari session has expired. Sign in again.' : `Lavari rejected the request (${result.status}).`;
    throw new ApiFailure(result.status, detail);
  }
  if (result.malformed) throw new Error('Lavari returned an unreadable response. Retry or contact support.');
  return result.body;
}

async function readTheme(expectedOrigin, appearance) {
  if (location.origin !== expectedOrigin) throw new Error('The Lavari tab changed.');
  const root = document.documentElement;
  const mode = appearance.mode === 'system' ? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light') : appearance.mode;
  if (root.dataset.theme !== mode || root.dataset.color !== appearance.color) return null;
  const style = getComputedStyle(root);
  const names = ['surface', 'on-surface', 'primary', 'on-primary', 'outline', 'surface-container'];
  return { mode, values: Object.fromEntries(names.map(name => [name, style.getPropertyValue(`--md-sys-color-${name}`).trim()])) };
}

async function applyTheme() {
  try {
    const appearance = await api('/api/account/appearance');
    const result = await chrome.scripting.executeScript({
      target: { tabId: await appTab() }, func: readTheme, args: [API_ORIGIN, appearance]
    });
    const theme = result[0]?.result;
    if (!theme) throw new Error('Open the saved appearance in Lavari to use its colors.');
    const keys = { surface: 'surface', 'on-surface': 'on-surface', primary: 'primary',
      'on-primary': 'on-primary', outline: 'outline', 'surface-container': 'container' };
    for (const [source, target] of Object.entries(keys)) {
      const color = theme.values[source];
      if (!color || !CSS.supports('color', color) || /(?:url|var)\s*\(/i.test(color)) throw new Error('Lavari returned an unsupported theme color.');
      document.documentElement.style.setProperty(`--${target}`, color);
    }
    document.documentElement.dataset.theme = theme.mode;
    document.documentElement.style.colorScheme = theme.mode;
    return true;
  } catch (error) {
    document.documentElement.removeAttribute('style');
    delete document.documentElement.dataset.theme;
    message(`Using the system theme: ${error.message}`);
    return false;
  }
}

async function refreshSession() {
  session = await api('/api/auth/me');
  $('identity').textContent = `Signed in as ${session.displayName}.`;
  integrationStatus = await api('/api/integrations/status');
  $('provider-status').textContent = integrationStatus.statusSummary;
  updateButtons();
  return applyTheme();
}

async function openAppForSignIn() {
  const tabs = await chrome.tabs.query({});
  const tab = tabs.find(item => {
    if (!item.url || !item.id) return false;
    try { return new URL(item.url).origin === API_ORIGIN; } catch { return false; }
  });
  if (tab?.id) {
    await chrome.tabs.update(tab.id, { active: true });
  } else {
    await chrome.tabs.create({ url: `${API_ORIGIN}/` });
  }
}

async function searchClients() {
  const data = await api(`/api/clients?page=1&pageSize=50&search=${encodeURIComponent($('client-search').value)}`);
  state.clients = data.items.map(item => ({ id: item.id, name: item.name }));
  state.clientId = '';
  state.jobId = '';
  state.jobs = [];
  renderSelect('client', state.clients, '', 'Select a client');
  renderSelect('job', [], '', 'Select a job');
  message(`${data.totalCount} matching clients. Select a client.`);
}

async function searchJobs() {
  if (!state.clientId) throw new Error('Select a client first.');
  const data = await api(`/api/jobs?clientId=${encodeURIComponent(state.clientId)}&page=1&pageSize=50&search=${encodeURIComponent($('job-search').value)}`);
  state.jobs = data.items.map(item => ({ id: item.id, name: item.name, currency: item.defaultCurrency }));
  state.jobId = '';
  renderSelect('job', state.jobs, '', 'Select a job');
  message(`${data.totalCount} matching jobs. Select a job.`);
}

function captureSupplierPage(expectedOrigin) {
  const maxLength = 16000;
  const maxNodes = 20000;
  const maxDepth = 64;
  const excluded = new Set([
    'script', 'style', 'noscript', 'svg', 'iframe', 'object', 'embed', 'template',
    'input', 'select', 'textarea', 'button', 'option', 'nav', 'header',
    'footer', 'aside', 'dialog', 'meta', 'link', 'canvas'
  ]);
  const excludedRoles = new Set(['navigation', 'banner', 'contentinfo', 'complementary', 'dialog', 'search']);
  const allowed = new Set([
    'main', 'article', 'section', 'div', 'p', 'br', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
    'span', 'strong', 'b', 'em', 'i', 'small', 'ul', 'ol', 'li', 'dl', 'dt', 'dd',
    'table', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td', 'img'
  ]);
  const block = new Set([
    'main', 'article', 'section', 'div', 'p', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
    'ul', 'ol', 'li', 'dl', 'dt', 'dd', 'table', 'tr', 'br'
  ]);
  const cleanUrl = value => {
    let url;
    try { url = new URL(value, location.href); } catch { return null; }
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password) return null;
    url.hash = '';
    for (const key of [...url.searchParams.keys()]) {
      const normalized = key.toLowerCase().replace(/[-_.]/g, '');
      if (['key', 'apikey', 'code'].includes(normalized) ||
          ['token', 'auth', 'signature', 'secret', 'password', 'session', 'cookie', 'credential']
            .some(fragment => normalized.includes(fragment))) {
        url.searchParams.delete(key);
      }
    }
    return url.href;
  };
  const sourceUrl = cleanUrl(location.href);
  if (!sourceUrl) throw new Error('Capture is available only on public HTTP(S) supplier pages.');
  if (new URL(sourceUrl).origin === expectedOrigin) {
    throw new Error('Capture a supplier page, not a Lavari page.');
  }
  const parts = [];
  const selectedProductOptions = new Map();
  let length = 0;
  let visited = 0;
  const append = value => {
    if (length >= maxLength) return false;
    const remaining = maxLength - length;
    parts.push(value.slice(0, remaining));
    length += Math.min(value.length, remaining);
    return value.length <= remaining;
  };
  const escapeText = value => value.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const escapeAttribute = value => escapeText(value).replace(/"/g, '&quot;');
  const visibleText = element => (element?.innerText || element?.textContent || '').replace(/\s+/g, ' ').trim();
  const isHiddenElement = element => {
    if (!element || element.nodeType !== 1) return false;
    if (element.hidden || element.hasAttribute?.('hidden') || element.hasAttribute?.('inert')) return true;
    const style = getComputedStyle(element);
    return style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse' ||
      Number(style.opacity) === 0;
  };
  const hasHiddenAncestor = (element, stopAt) => {
    let current = element;
    while (current && current !== stopAt && current.nodeType === 1) {
      if (isHiddenElement(current)) return true;
      current = current.parentElement;
    }
    return false;
  };
  const isSensitiveForm = form => {
    if (form.querySelector?.('input[type="password"]')) return true;
    const signature = [
      form.getAttribute?.('id'),
      form.getAttribute?.('name'),
      form.getAttribute?.('aria-label'),
      form.getAttribute?.('role')
    ].filter(Boolean).join(' ');
    return /\b(login|log-?in|sign-?in|register|sign-?up|password|account|subscribe|newsletter|search|payment|billing|credit.?card)\b/i.test(signature);
  };
  const textFromIds = ids => (ids || '').trim().split(/\s+/).filter(Boolean)
    .map(id => visibleText(document.getElementById?.(id)))
    .filter(Boolean).join(' ').trim();
  const isPlaceholderOption = (text, option) => {
    const normalized = (text || '').trim();
    if (!normalized || option?.disabled) return true;
    return /^(?:[-–—\s]*)?(?:choose|select|please\s+select|pick)\b/i.test(normalized);
  };
  const selectedOptionLabel = control => {
    const tag = control.tagName.toLowerCase();
    const fieldset = control.closest?.('fieldset');
    const legend = fieldset?.querySelector?.('legend');
    const group = control.closest?.(
      '[data-option-name], [data-product-option], [data-attribute-code], [role="group"], [role="radiogroup"], [role="listbox"], .swatch-attribute'
    );
    const labelledBy = textFromIds(control.getAttribute?.('aria-labelledby')) ||
      textFromIds(group?.getAttribute?.('aria-labelledby'));
    const controlLabels = tag === 'select'
      ? Array.from(control.labels || []).map(visibleText).filter(Boolean).join(' ')
      : '';
    const groupLabel = visibleText(group?.querySelector?.('.swatch-attribute-label, [data-option-label], label'));
    const raw = group?.getAttribute?.('data-option-name') ||
      group?.getAttribute?.('data-product-option') ||
      labelledBy ||
      visibleText(legend) ||
      controlLabels ||
      groupLabel ||
      group?.getAttribute?.('aria-label') ||
      control.getAttribute?.('aria-label') ||
      group?.getAttribute?.('data-attribute-code') ||
      control.getAttribute?.('name') || '';
    let label = raw.trim();
    if (/^options?\b/i.test(label)) label = label.replace(/^options?\b\s*/i, '');
    if (label.startsWith('[') || label.startsWith('(')) label = label.slice(1);
    if (label.endsWith(']') || label.endsWith(')')) label = label.slice(0, -1);
    label = label.replace(/:+$/, '').trim();
    if (!label || !/\b(size|dimension|dimensions|width|height|length|depth|material|frame|colou?r|finish|fabric|wood|timber|orientation|style|shape|configuration|base|top|leg|legs|option|variant)\b/i.test(label) ||
        /password|credential|token|session|email|address|account|payment|gift.?card|phone|mobile|billing|shipping/i.test(label)) return null;
    return label;
  };
  const captureSelectedOption = control => {
    if (!control || control.disabled) return;
    const tag = control.tagName.toLowerCase();
    const role = control.getAttribute?.('role');
    let values = [];
    if (tag === 'select') {
      values = Array.from(control.selectedOptions || [])
        .filter(option => !isPlaceholderOption(visibleText(option), option))
        .map(visibleText).filter(Boolean);
    } else if (tag === 'input') {
      const type = (control.getAttribute?.('type') || '').toLowerCase();
      if (!['radio', 'checkbox'].includes(type) || !control.checked) return;
      values = Array.from(control.labels || []).map(visibleText).filter(Boolean);
    } else if (tag === 'button' && control.getAttribute?.('aria-pressed') === 'true') {
      values = [visibleText(control)].filter(Boolean);
    } else if (role === 'option' && control.getAttribute?.('aria-selected') === 'true') {
      values = [visibleText(control)].filter(Boolean);
    } else if (role === 'radio' && control.getAttribute?.('aria-checked') === 'true') {
      values = [visibleText(control) || control.getAttribute?.('aria-label') || ''].filter(Boolean);
    } else {
      return;
    }

    const label = selectedOptionLabel(control);
    if (!label || !values.length) return;
    const key = label.toLowerCase();
    const entry = selectedProductOptions.get(key) || { label, values: new Set() };
    for (const value of values) entry.values.add(value);
    selectedProductOptions.set(key, entry);
  };
  const captureSelectIfVisible = (select, stopAt) => {
    const container = select.closest?.(
      '[role="listbox"], [data-attribute-code], [data-option-name], [data-product-option], .swatch-attribute, fieldset'
    );
    const enhancedVisible = Boolean(container) && !hasHiddenAncestor(container, stopAt) &&
      Boolean(container.querySelector?.('[role="combobox"], .select2-selection'));
    if (!hasHiddenAncestor(select, stopAt) || enhancedVisible) {
      captureSelectedOption(select);
    }
  };
  const visit = (node, depth) => {
    if (length >= maxLength || visited++ >= maxNodes || depth > maxDepth) return;
    if (node.nodeType === 3) {
      const text = node.nodeValue?.replace(/\s+/g, ' ').trim();
      if (text) append(escapeText(text) + ' ');
      return;
    }
    if (node.nodeType !== 1) return;
    const tag = node.tagName.toLowerCase();
    if (tag === 'select') {
      captureSelectIfVisible(node, null);
      return;
    }
    if (node.hidden || node.hasAttribute('hidden') ||
        node.hasAttribute('inert') || node.getAttribute('aria-hidden') === 'true' ||
        excludedRoles.has(node.getAttribute('role')) ||
        node.hasAttribute('contenteditable') || node.getAttribute('type')?.toLowerCase() === 'password') return;
    const style = getComputedStyle(node);
    if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse' ||
        Number(style.opacity) === 0) return;

    if (tag === 'form') {
      if (isSensitiveForm(node)) return;
      for (const control of node.querySelectorAll?.('input, select, button, [role="option"], [role="radio"]') || []) {
        if (control.tagName.toLowerCase() === 'select') {
          captureSelectIfVisible(control, node);
        } else if (!hasHiddenAncestor(control, node)) {
          captureSelectedOption(control);
        }
      }
      for (const child of node.childNodes) {
        if (visited >= maxNodes || length >= maxLength) break;
        visit(child, depth + 1);
      }
      return;
    }
    if (['input', 'select', 'button'].includes(tag) || ['option', 'radio'].includes(node.getAttribute('role'))) {
      captureSelectedOption(node);
      return;
    }
    if (excluded.has(tag)) return;

    if (tag === 'img') {
      const src = cleanUrl(node.getAttribute('src') || '');
      if (src) {
        const alt = node.getAttribute('alt') || '';
        append(`<img src="${escapeAttribute(src)}"${alt ? ` alt="${escapeAttribute(alt)}"` : ''}>`);
      }
      return;
    }

    const startParts = parts.length;
    const startLength = length;
    const outputTag = allowed.has(tag) ? tag : null;
    if (block.has(tag)) append('<br>');
    if (outputTag) append(`<${outputTag}>`);
    const contentStartParts = parts.length;
    for (const child of node.childNodes) {
      if (visited >= maxNodes || length >= maxLength) break;
      visit(child, depth + 1);
    }
    if (parts.length === contentStartParts && tag !== 'br') {
      parts.length = startParts;
      length = startLength;
      return;
    }
    if (outputTag && tag !== 'br') append(`</${outputTag}>`);
  };

  visit(document.body, 0);
  let html = parts.join('').trim();
  const optionHtml = [...selectedProductOptions.values()].map(option =>
    `<dl><dt>Selected product option: ${escapeText(option.label)}</dt><dd>${escapeText([...option.values].join(', '))}</dd></dl>`
  ).join('');
  if (optionHtml) {
    const contentBudget = Math.max(0, maxLength - optionHtml.length - 4);
    if (html.length > contentBudget) {
      html = html.slice(0, contentBudget);
      const boundary = html.lastIndexOf('>');
      if (boundary > 0) html = html.slice(0, boundary + 1);
    }
    html = `${html}<br>${optionHtml}`;
  }
  if (!html) throw new Error('No visible product content was found on this page.');
  if (html.length === maxLength) {
    const boundary = html.lastIndexOf('>');
    if (boundary > 0) html = html.slice(0, boundary + 1);
  }
  return { url: sourceUrl, html };
}

async function captureActiveSupplierPage({ silent = false } = {}) {
  const tabs = await chrome.tabs.query({ active: true, currentWindow: true });
  const tab = tabs[0];
  if (!tab?.id) {
    if (!silent) message('Open a supplier product page to capture its visible details.');
    return false;
  }
  try {
    const activeUrl = new URL(tab.url);
    if (!['http:', 'https:'].includes(activeUrl.protocol) || activeUrl.origin === API_ORIGIN) {
      if (!silent) message('Open a supplier product page to capture its visible details.');
      return false;
    }
  } catch {
    if (!silent) message('Open a supplier product page to capture its visible details.');
    return false;
  }
  const result = await chrome.scripting.executeScript({
    target: { tabId: tab.id },
    func: captureSupplierPage,
    args: [API_ORIGIN]
  });
  const captured = result[0]?.result;
  if (!captured?.html || captured.html.length > 16000) {
    throw new Error('The visible product content could not be captured within the supported size.');
  }
  capturedPageText = captured.html;
  $('source').value = captured.url;
  if (!silent) message('Visible supplier details captured. Choose how to process them below.');
  updateButtons();
  await persist();
  return true;
}

async function operation(work) {
  if (busy) return;
  await setBusy(true);
  try { await work(); }
  catch (error) { message(error.message || 'The operation failed. Retry or contact support.', true); }
  finally {
    try { await persist(); } catch { message('The draft could not be preserved in this browser session.', true); }
    await setBusy(false);
  }
}

$('connect').addEventListener('click', async () => {
  if (busy) return;
  const parsed = new URL(API_ORIGIN);
  try {
    const granted = await chrome.permissions.request({ origins: [`${parsed.protocol}//${parsed.hostname}/*`] });
    if (!granted) throw new Error('Browser permission for the configured Lavari address is required.');
    await operation(async () => {
      try { await appTab(); }
      catch {
        await openAppForSignIn();
        message('Sign in on the Lavari page, then return here and continue.');
        return;
      }
      try {
        const themed = await refreshSession();
        if (themed) message(`Signed in as ${session.displayName}.`);
      } catch (error) {
        if (!(error instanceof ApiFailure) || error.status !== 401) throw error;
        await openAppForSignIn();
        message('Sign in on the Lavari page, then return here and continue.');
      }
    });
  } catch (error) {
    message(error.message || 'Could not connect to Lavari.', true);
  }
});

$('find-clients').addEventListener('click', () => operation(searchClients));
$('find-jobs').addEventListener('click', () => operation(searchJobs));
$('client').addEventListener('change', () => operation(async () => {
  state.clientId = $('client').value; state.jobId = ''; state.jobs = [];
  renderSelect('job', [], '', 'Select a job');
  if (state.clientId) await searchJobs();
}));
$('job').addEventListener('change', () => {
  state.jobId = $('job').value;
  const job = state.jobs.find(item => item.id === state.jobId);
  if (job?.currency) $('currency').value = job.currency;
  updateButtons();
  persist().catch(() => message('The draft could not be preserved in this browser session.', true));
});

function applySuggestion(draft) {
  let extracted;
  try { extracted = JSON.parse(draft.extractedJson); }
  catch { throw new Error('The returned draft could not be read. Enter the line item manually.'); }
  if (!$('title').value.trim() && typeof extracted.name === 'string') $('title').value = extracted.name;
  if (!$('description').value.trim() && typeof extracted.description === 'string') {
    $('description').value = extracted.description;
  }
  const suppliedAttributes = [
    ...(Array.isArray(extracted.attributes) ? extracted.attributes : [])
      .map(item => ({ ...item, group: 'Product attributes' })),
    ...(Array.isArray(extracted.identifiers) ? extracted.identifiers : [])
      .map(item => ({ ...item, group: 'Product attributes' })),
    ...(Array.isArray(extracted.customFields) ? extracted.customFields : [])
      .map(item => ({ ...item, group: 'Selected options & custom fields' }))
  ];
  const suggestedSku = typeof extracted.sku === 'string' && extracted.sku.trim()
    ? extracted.sku
    : suppliedAttributes.find(item =>
      (typeof item?.key === 'string' && item.key.toLowerCase() === 'sku') ||
      (typeof item?.label === 'string' && item.label.trim().toLowerCase() === 'sku'))?.value;
  if (!$('sku').value.trim() && typeof suggestedSku === 'string' && suggestedSku.trim()) {
    $('sku').value = suggestedSku.trim().slice(0, 100);
  }
  const suggestedAttributes = suppliedAttributes.filter(item =>
    !(typeof item?.key === 'string' && item.key.toLowerCase() === 'sku') &&
    !(typeof item?.label === 'string' && item.label.trim().toLowerCase() === 'sku'));
  if (suggestedAttributes.length) {
    const merged = [...attributeValues(), ...suggestedAttributes
      .filter(item => typeof item?.label === 'string' && typeof item?.value === 'string')]
      .reduce((all, item) => {
        const label = item.label.trim();
        const key = typeof item.key === 'string' && /^[a-z0-9][a-z0-9_-]{0,79}$/i.test(item.key)
          ? item.key : attributeKey(label);
        const unit = typeof item.unit === 'string' ? item.unit : '';
        const existing = all.find(saved => saved.group === item.group &&
          saved.label === label && saved.value === item.value.trim() && saved.unit === unit);
        if (existing) return all;
        let uniqueKey = key;
        if (item.group === 'Selected options & custom fields') {
          let suffix = 2;
          while (all.some(saved => saved.key.toLowerCase() === uniqueKey.toLowerCase())) {
            uniqueKey = `${key.slice(0, 72)}-${suffix++}`;
          }
        }
        if (label && item.value.trim() && !all.some(saved => saved.key.toLowerCase() === uniqueKey.toLowerCase())) {
          all.push({
            key: uniqueKey, label, value: item.value.trim(),
            valueType: ['text', 'number', 'url', 'date'].includes(item.valueType) ? item.valueType : 'text',
            unit,
            group: item.group
          });
        }
        return all;
      }, []);
    setAttributes(merged.slice(0, 25));
  }
  const selectedCurrency = $('currency').value.trim().toUpperCase();
  let currencyWarning = '';
  if (extracted.candidateRrpCents != null && $('rrp').value === '0.00' &&
      typeof extracted.currency === 'string' && extracted.currency.toUpperCase() === selectedCurrency) {
    $('rrp').value = LavariExtensionCore.toAmount(extracted.candidateRrpCents);
  } else if (extracted.candidateRrpCents != null &&
      typeof extracted.currency === 'string' && extracted.currency.toUpperCase() !== selectedCurrency) {
    currencyWarning = ' The suggested price uses a different currency; enter it manually if appropriate.';
  }
  if (Array.isArray(extracted.imageUrls)) {
    const existingUrls = $('image-urls').value.split('\n').map(line => line.trim()).filter(Boolean);
    const mergedUrls = [...new Set([
      ...existingUrls,
      ...extracted.imageUrls
        .filter(url => typeof url === 'string' && url.trim())
        .map(url => url.trim())
    ])].slice(0, 10);
    if (mergedUrls.length) $('image-urls').value = mergedUrls.join('\n');
  }
  updateButtons();
  const source = draft.providerName === 'Gemini' ? 'Gemini' : 'Local heuristic';
  message(`${source} suggestions are ready. Verify every field before saving.${currencyWarning}`);
}

function sourceImageUrls() {
  if (!can('image_library', 2)) return [];
  const urls = [];
  const seen = new Set();
  for (const rawLine of $('image-urls').value.split('\n')) {
    const line = rawLine.trim();
    if (!line) continue;
    const valid = LavariExtensionCore.sourceUrl(line);
    if (!valid || seen.has(valid)) continue;
    if (urls.length >= 10) throw new Error('A line item can queue at most 10 supplier images.');
    seen.add(valid);
    urls.push(valid);
  }
  return urls;
}

async function processSupplierPage(useGemini) {
  await captureActiveSupplierPage({ silent: true });
  if (!capturedPageText) throw new Error('Open the companion on a supplier product page to capture its visible details.');
  const extraPrompt = $('prompt').value.trim();
  const draft = await api('/api/integrations/supplier-capture', 'POST', {
    clientId: state.clientId, jobId: state.jobId, sourceUrl: LavariExtensionCore.sourceUrl($('source').value),
    pageTextContent: capturedPageText,
    prompt: useGemini ? (extraPrompt || null) : null,
    currencyHint: $('currency').value.trim().toUpperCase(),
    useGemini,
    userConfirmedConsent: true,
    userConfirmedProviderConsent: useGemini
  });
  applySuggestion(draft);
}

$('analyze-local').addEventListener('click', () => operation(() => processSupplierPage(false)));
$('analyze-gemini').addEventListener('click', () => operation(() => processSupplierPage(true)));

function lineItem() {
  const currency = $('currency').value.trim().toUpperCase();
  if (!LavariExtensionCore.currencies.has(currency)) throw new Error('Choose a supported two-decimal currency.');
  return {
    clientId: state.clientId, title: $('title').value.trim(), sourceUrl: LavariExtensionCore.sourceUrl($('source').value),
    description: $('description').value.trim() || null, roomOrArea: $('room').value.trim() || null,
    sku: $('sku').value.trim() || null,
    selectedAttributes: lineItemAttributes(),
    requirementsNote: $('requirements').value.trim() || null,
    quantityMilli: LavariExtensionCore.scaledInteger($('quantity').value, 3, 'Quantity', true),
    unit: $('unit').value.trim(), currency,
    costCents: LavariExtensionCore.scaledInteger($('cost').value, 2, 'Cost'),
    rrpCents: LavariExtensionCore.scaledInteger($('rrp').value, 2, 'RRP'),
    unitSellPriceCents: LavariExtensionCore.scaledInteger($('sell').value, 2, 'Sell price'),
    sourceImageUrls: sourceImageUrls(),
    notes: $('notes').value.trim() || null
  };
}

$('line-form').addEventListener('submit', event => {
  event.preventDefault();
  if ($('save').disabled) return;
  navigator.locks.request('lavari-line-item-save', { ifAvailable: true }, async lock => {
    if (!lock) { message('Another companion window is already saving.', true); return; }
    await operation(async () => {
    const item = lineItem();
    const action = { recordType: 'Job', recordId: state.jobId };
    const lease = await api('/api/locks/modify', 'POST', action);
    if (!lease.isHeldByCurrentSession || !lease.leaseId || lease.fencingVersion == null) {
      if (lease.isCurrentSessionQueued) await api('/api/locks/cancel-queue', 'POST', action);
      throw new Error('The job is being edited elsewhere. Wait for it to be free and try again.');
    }
    action.leaseId = lease.leaseId; action.fencingVersion = lease.fencingVersion;
    let saved = false;
    try {
      state.pendingSave = true;
      await persist();
      await api(`/api/jobs/${encodeURIComponent(state.jobId)}/line-items`, 'POST', { ...item, ...action });
      saved = true;
      state.pendingSave = false;
      for (const id of fields.slice(2)) setFieldValue(id, defaults[id] || '');
      await persist();
    } catch (error) {
      if (!saved && error instanceof ApiFailure && error.status >= 400 && error.status < 500) state.pendingSave = false;
      if (saved) {
        state.pendingSave = true;
        throw new Error('The line item was saved, but the draft could not be cleared. Check the job before trying again.');
      }
      throw error;
    } finally {
      try { await api('/api/locks/release', 'POST', action); }
      catch (error) {
        if (saved) message(`Line item saved, but the edit lock could not be released: ${error.message}`, true);
        else message(`Could not release the edit lock: ${error.message}`, true);
      }
    }
    if (!$('error').hidden) return;
    message(item.sourceImageUrls.length
      ? `Line item added to the selected job. ${item.sourceImageUrls.length} supplier image(s) queued for Media Library processing.`
      : 'Line item added to the selected job.');
    });
  }).catch(() => message('Could not coordinate saving across companion windows.', true));
});

$('acknowledge').addEventListener('click', () => {
  state.pendingSave = false;
  updateButtons();
  persist().catch(() => message('The draft could not be preserved in this browser session.', true));
});
$('manage-attributes').addEventListener('click', () => $('attribute-dialog').showModal());
$('close-attributes').addEventListener('click', () => $('attribute-dialog').close());
$('add-attribute').addEventListener('click', () => {
  if (attributes.length >= 25) return message('A line item can contain at most 25 attributes.', true);
  attributes = [...attributes, {
    key: 'attribute', label: '', value: '', valueType: 'text', unit: '', group: 'Product attributes'
  }];
  setAttributes(attributes);
  updateButtons();
  persist().catch(() => message('The draft could not be preserved in this browser session.', true));
});
$('discard').addEventListener('click', () => operation(async () => {
  if (!confirm('Discard the current draft?')) return;
  for (const id of fields.slice(2)) setFieldValue(id, defaults[id] || '');
  state.pendingSave = false;
  message('Draft discarded.');
}));
$('open-window').addEventListener('click', () => {
  chrome.windows.create({ url: chrome.runtime.getURL('popup.html'), type: 'popup', width: 440, height: 850 })
    .catch(() => message('Could not open the companion window.', true));
});
for (const id of fields) $(id).addEventListener('input', () => {
  updateButtons();
  if (initialized) persist().catch(() => message('The draft could not be preserved in this browser session.', true));
});
$('attributes').addEventListener('change', () => {
  if (initialized) persist().catch(() => message('The draft could not be preserved in this browser session.', true));
});
matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => {
  if (session) setTimeout(() => applyTheme(), 150);
});

(async () => {
  try {
    const saved = (await chrome.storage.session.get('draft')).draft;
    if (saved) {
      delete saved.origin;
      state = { ...state, ...saved };
    }
    if (!state.session) state.session = `extension-${crypto.randomUUID()}`;
    for (const id of fields) {
      const value = state.values?.[id] ?? defaults[id] ?? '';
      setFieldValue(id, id === 'prompt' && String(value).trim() === LEGACY_DEFAULT_PROMPT ? '' : value);
    }
    renderSelect('client', state.clients, state.clientId, 'Select a client');
    renderSelect('job', state.jobs, state.jobId, 'Select a job');
    initialized = true;
    updateButtons();
    try { await captureActiveSupplierPage(); }
    catch (error) { message(error.message || 'The supplier page could not be captured.', true); }
    const parsed = new URL(API_ORIGIN);
    const granted = await chrome.permissions.contains({
      origins: [`${parsed.protocol}//${parsed.hostname}/*`]
    });
    if (granted) {
      try { await refreshSession(); }
      catch (error) {
        if (!(error instanceof ApiFailure) || error.status !== 401) throw error;
        message('Sign in on the Lavari page, then continue here.');
      }
    }
  } catch (error) {
    initialized = true;
    updateButtons();
    message(error.message || 'Could not restore the browser session.', true);
  }
})();
