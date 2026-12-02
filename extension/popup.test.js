'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const core = require('./core.js');
const config = { apiOrigin: 'https://lavari.com.au' };

class Element {
  constructor(tagName = 'div') {
    this.tagName = tagName.toUpperCase();
    this.value = '';
    this.checked = false;
    this.hidden = false;
    this.disabled = false;
    this.textContent = '';
    this.dataset = {};
    this.style = { setProperty() {}, removeProperty() {} };
    this.listeners = {};
    this.children = [];
  }
  addEventListener(name, callback) { this.listeners[name] = callback; }
  append(child) { this.children.push(child); }
  replaceChildren(...children) { this.children = children; }
  showModal() { this.open = true; }
  close() { this.open = false; }
  add() {}
  checkValidity() { return true; }
  removeAttribute() {}
}

test('Supplier capture has no checkbox or HTML editor and offers explicit local or Gemini processing', async () => {
  const popupHtml = fs.readFileSync(path.join(__dirname, 'popup.html'), 'utf8');
  const supplierSection = popupHtml.split('<section aria-labelledby="capture-title">')[1].split('</section>')[0];
  assert.doesNotMatch(supplierSection, /type="checkbox"|id="page-text"/);
  assert.match(supplierSection, /id="analyze-local"/);
  assert.match(supplierSection, /id="analyze-gemini"/);

  const elements = new Map();
  const getElement = id => {
    if (!elements.has(id)) elements.set(id, new Element());
    return elements.get(id);
  };
  const saved = {
    session: 'extension-test',
    clients: [{ id: 'client-id', name: 'Client' }],
    jobs: [{ id: 'job-id', name: 'Job', currency: 'AUD' }],
    clientId: 'client-id',
    jobId: 'job-id',
    values: {
      source: '',
      prompt: '',
      title: 'Manually entered title',
      description: '',
      attributes: '',
      currency: 'AUD',
      rrp: '0.00',
      notes: ''
    }
  };
  const captureRequests = [];
  let lineItemRequest;
  let persistedDraft;
  const permissions = {
    clients: 1, jobs: 2, job_line_items: 2, supplier_capture: 2, llm_administration: 1, image_library: 2
  };
  const chrome = {
    storage: { session: { get: async () => ({ draft: saved }), set: async value => { persistedDraft = value.draft; } } },
    permissions: { contains: async () => true },
    tabs: {
      query: async query => query?.active
        ? [{ id: 2, url: 'https://supplier.example/item?variant=large&session_token=private' }]
        : [{ id: 1, url: 'https://lavari.com.au/' }]
    },
    scripting: {
      executeScript: async ({ func, args }) => {
        if (func.name === 'captureSupplierPage') {
          return [{ result: func(...args) }];
        }
        if (func.name === 'callOnApp') {
          const [, apiPath, method, body] = args;
          if (apiPath === '/api/auth/me') {
            return [{ result: { status: 200, body: { displayName: 'Test User', effectivePermissions: permissions } } }];
          }
          if (apiPath === '/api/integrations/status') {
            return [{ result: { status: 200, body: { geminiExtractionReady: true, statusSummary: 'Gemini ready.' } } }];
          }
          if (apiPath === '/api/account/appearance') {
            return [{ result: { status: 200, body: { mode: 'light', color: 'blue' } } }];
          }
          if (apiPath === '/api/integrations/supplier-capture' && method === 'POST') {
            captureRequests.push(body);
            return [{
              result: {
                status: 200,
                body: {
                  providerName: 'Gemini',
                  extractedJson: JSON.stringify({
                    name: 'Suggested product',
                    description: 'Suggested description',
                    candidateRrpCents: 12345,
                    currency: 'AUD',
                    sku: 'ABC-123',
                    attributes: [
                      { key: 'finish', label: 'Finish', value: 'Brushed brass', valueType: 'text', unit: null },
                      { key: 'selectedsize', label: 'Catalog size', value: 'Large', valueType: 'text', unit: null }
                    ],
                    identifiers: [{ key: 'material', label: 'Material', value: 'Brass', valueType: 'text', unit: null }],
                    customFields: [
                      { key: 'selectedsize', label: 'Selected size', value: '500x760', valueType: 'text', unit: 'mm' },
                      { key: 'selectedframecolor', label: 'Selected frame color', value: 'black', valueType: 'text', unit: null },
                      { key: 'framewidth', label: 'Frame width', value: '500', valueType: 'number', unit: 'mm' }
                    ],
                    imageUrls: ['https://supplier.example/image.jpg'],
                    requiresUserReview: true
                  })
                }
              }
            }];
          }
          if (apiPath === '/api/locks/modify') {
            return [{ result: { status: 200, body: { isHeldByCurrentSession: true, leaseId: 'lease-id', fencingVersion: 1 } } }];
          }
          if (apiPath === '/api/jobs/job-id/line-items' && method === 'POST') {
            lineItemRequest = body;
            return [{ result: { status: 201, body: {} } }];
          }
          if (apiPath === '/api/locks/release') {
            return [{ result: { status: 200, body: {} } }];
          }
          throw new Error(`Unexpected API request: ${apiPath}`);
        }
        return [{
          result: {
            mode: 'light',
            values: {
              surface: '#fff', 'on-surface': '#111', primary: '#2255aa',
              'on-primary': '#fff', outline: '#777', 'surface-container': '#eee'
            }
          }
        }];
      }
    }
  };
  const text = value => ({ nodeType: 3, nodeValue: value });
  const element = (tagName, childNodes = [], attributes = {}) => ({
    nodeType: 1,
    tagName: tagName.toUpperCase(),
    childNodes,
    textContent: childNodes.map(child => child.nodeType === 3 ? child.nodeValue : child.textContent || '').join(''),
    hidden: false,
    checked: false,
    disabled: false,
    labels: [],
    hasAttribute: name => Object.hasOwn(attributes, name),
    getAttribute: name => attributes[name] ?? null
  });
  const context = {
    chrome,
    document: {
      getElementById: getElement,
      createElement: tagName => new Element(tagName),
      documentElement: { style: { setProperty() {} }, dataset: {}, removeAttribute() {} }
    },
    location: { href: 'https://supplier.example/item?variant=large&session_token=private#details' },
    getComputedStyle: () => ({ display: 'block', visibility: 'visible', opacity: '1' }),
    Option: class { constructor(text, value) { this.text = text; this.value = value; } },
    URL,
    CSS: { supports: () => true },
    matchMedia: () => ({ matches: false, addEventListener() {} }),
    crypto: require('node:crypto'),
    confirm: () => true,
    navigator: { locks: { request: async (_name, _options, callback) => callback({}) } },
    setTimeout,
    clearTimeout,
    LavariExtensionCore: core,
    LavariExtensionConfig: config
  };
  context.document.body = element('body', [
    element('main', [
      element('h1', [text('Magnus Console Table')]),
      element('p', [text('RRP AUD $2,275.00')]),
      (() => {
        const legend = element('legend', [text('Image size')]);
        const label = element('label', [text('500x760')]);
        const radio = element('input', [], { type: 'radio', name: 'options[Image size]' });
        radio.checked = true;
        radio.labels = [label];
        const fieldset = element('fieldset', [legend, label, radio]);
        radio.closest = selector => selector === 'fieldset' ? fieldset : null;
        fieldset.querySelector = selector => selector === 'legend' ? legend : null;
        const material = element('select', [], { name: 'options[Material]' });
        material.selectedOptions = [element('option', [text('Linen')])];
        material.closest = () => null;
        const frameLegend = element('legend', [text('Frame')]);
        const frameLabel = element('label', [text('Black')]);
        const frameRadio = element('input', [], { type: 'radio', name: 'options[Frame]' });
        frameRadio.checked = true;
        frameRadio.labels = [frameLabel];
        const frameFieldset = element('fieldset', [frameLegend, frameLabel, frameRadio]);
        frameRadio.closest = selector => selector === 'fieldset' ? frameFieldset : null;
        frameFieldset.querySelector = selector => selector === 'legend' ? frameLegend : null;
        const form = element('form', [fieldset, material, frameFieldset]);
        form.querySelectorAll = () => [radio, material, frameRadio];
        return form;
      })(),
      element('header', [text('Private account name')]),
      element('script', [text('private script content')]),
      element('input', [], { type: 'password', value: 'private password' }),
      element('div', [text('Hidden account data')], { hidden: '' }),
      element('div', [text('Navigation account data')], { role: 'navigation' })
    ])
  ]);

  vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'popup.js'), 'utf8'), context);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(getElement('capture').listeners.click, undefined);
  assert.equal(getElement('source').value, 'https://supplier.example/item?variant=large');
  assert.equal(getElement('prompt').value, '');
  await getElement('analyze-local').listeners.click();

  assert.equal(captureRequests[0].useGemini, false);
  assert.equal(captureRequests[0].userConfirmedProviderConsent, false);
  assert.match(captureRequests[0].pageTextContent, /Magnus Console Table/);
  assert.match(captureRequests[0].pageTextContent, /RRP AUD \$2,275\.00/);
  assert.match(captureRequests[0].pageTextContent, /Selected product option: Image size/);
  assert.match(captureRequests[0].pageTextContent, /500x760/);
  assert.match(captureRequests[0].pageTextContent, /Selected product option: Material/);
  assert.match(captureRequests[0].pageTextContent, /Linen/);
  assert.match(captureRequests[0].pageTextContent, /Selected product option: Frame/);
  assert.match(captureRequests[0].pageTextContent, /Black/);
  assert.doesNotMatch(captureRequests[0].pageTextContent,
    /Private account name|private script content|private password|Hidden account data|Navigation account data/);
  assert.equal(captureRequests[0].prompt, null);
  assert.equal(captureRequests[0].userConfirmedConsent, true);
  assert.equal(captureRequests[0].currencyHint, 'AUD');

  await getElement('analyze-gemini').listeners.click();
  assert.equal(captureRequests[1].useGemini, true);
  assert.equal(captureRequests[1].sourceUrl, 'https://supplier.example/item?variant=large');
  assert.match(captureRequests[1].pageTextContent, /Magnus Console Table/);
  assert.equal(captureRequests[1].prompt, null);
  assert.equal(captureRequests[1].currencyHint, 'AUD');
  assert.equal(captureRequests[1].userConfirmedConsent, true);
  assert.equal(captureRequests[1].userConfirmedProviderConsent, true);

  getElement('prompt').value = 'Also extract warranty';
  await getElement('analyze-gemini').listeners.click();
  assert.equal(captureRequests[2].prompt, 'Also extract warranty');
  assert.equal(getElement('title').value, 'Manually entered title');
  assert.equal(getElement('description').value, 'Suggested description');
  const attributesContainer = getElement('attributes');
  const rows = attributesContainer.children.filter(child => child.className === 'attribute-row');
  assert.equal(getElement('sku').value, 'ABC-123');
  assert.equal(rows.length, 6, rows.map(row => row.children[0]?.children[0]?.value).join(', '));
  const groups = attributesContainer.children.filter(child => child.tagName === 'H3').map(child => child.textContent);
  assert.deepEqual(groups, ['Product attributes', 'Selected options & custom fields']);
  const getRowField = (row, label) => row.children.find(child =>
    child.tagName === 'LABEL' && child.textContent === label)?.children[0];
  const selectedSize = rows.find(row => getRowField(row, 'Attribute label')?.value === 'Selected size');
  assert.equal(getRowField(selectedSize, 'Value').value, '500x760');
  assert.ok(attributesContainer.children.indexOf(selectedSize) >
    attributesContainer.children.findIndex(child => child.textContent === 'Selected options & custom fields'));
  assert.equal(getRowField(selectedSize, 'Unit (optional)').value, 'mm');
  assert.equal(getRowField(selectedSize, 'Value type').value, 'text');
  const summary = getElement('attribute-summary').children.map(item => item.textContent).join('\n');
  assert.match(summary, /Selected size: 500x760 mm \(text\)/);
  assert.match(summary, /Selected frame color: black/);
  getElement('manage-attributes').listeners.click();
  assert.equal(getElement('attribute-dialog').open, true);
  getElement('close-attributes').listeners.click();
  assert.equal(getElement('attribute-dialog').open, false);
  const frameWidth = rows.find(row => getRowField(row, 'Attribute label')?.value === 'Frame width');
  assert.equal(getRowField(frameWidth, 'Value').type, 'number');
  assert.equal(getRowField(frameWidth, 'Value type').value, 'number');
  assert.equal(getElement('rrp').value, '123.45');
  assert.equal(getElement('notes').value.includes('SKU: ABC-123'), false);
  assert.equal(getElement('image-urls').value, 'https://supplier.example/image.jpg');
  assert.ok(persistedDraft.values.attributes.some(attribute => attribute.key === 'selectedsize'));
  assert.ok(persistedDraft.values.attributes.some(attribute =>
    attribute.key === 'selectedsize-2' && attribute.label === 'Selected size'));

  getElement('line-form').listeners.submit({ preventDefault() {} });
  await new Promise(resolve => setImmediate(resolve));
  assert.ok(lineItemRequest.selectedAttributes.some(attribute =>
    attribute.key === 'selectedsize-2' && attribute.value === '500x760' && attribute.unit === 'mm'));
  assert.ok(lineItemRequest.selectedAttributes.some(attribute =>
    attribute.key === 'selectedsize' && attribute.value === 'Large'));
  assert.equal(lineItemRequest.sku, 'ABC-123');
  assert.equal(lineItemRequest.selectedAttributes.some(attribute =>
    attribute.key === 'sku'), false);
  assert.ok(lineItemRequest.selectedAttributes.some(attribute =>
    attribute.key === 'framewidth' && attribute.valueType === 'number' && attribute.value === '500'));
  assert.deepEqual([...lineItemRequest.sourceImageUrls], ['https://supplier.example/image.jpg']);
  assert.equal(getElement('image-urls').value, '');
  assert.match(getElement('status').textContent, /1 supplier image\(s\) queued for Media Library processing/);
});

test('Extension omits sourceImageUrls when user lacks image library alter permission', async () => {
  const elements = new Map();
  const getElement = id => {
    if (!elements.has(id)) elements.set(id, new Element());
    return elements.get(id);
  };
  const saved = {
    session: 'extension-no-img',
    clients: [{ id: 'client-id', name: 'Client' }],
    jobs: [{ id: 'job-id', name: 'Job', currency: 'AUD' }],
    clientId: 'client-id',
    jobId: 'job-id',
    values: {
      source: 'https://supplier.example/item',
      prompt: '',
      title: 'Manual Chair',
      description: '',
      attributes: [],
      currency: 'AUD',
      rrp: '10.00',
      'image-urls': 'https://supplier.example/image.jpg',
      notes: ''
    }
  };
  let lineItemRequest;
  const permissions = { clients: 1, jobs: 2, job_line_items: 2, supplier_capture: 2 };
  const chrome = {
    storage: { session: { get: async () => ({ draft: saved }), set: async () => {} } },
    permissions: { contains: async () => true },
    tabs: {
      query: async query => query?.active
        ? [{ id: 2, url: 'https://lavari.com.au/' }]
        : [{ id: 1, url: 'https://lavari.com.au/' }]
    },
    scripting: {
      executeScript: async ({ func, args }) => {
        if (func.name === 'callOnApp') {
          const [, apiPath, method, body] = args;
          if (apiPath === '/api/auth/me') {
            return [{ result: { status: 200, body: { displayName: 'Test User', effectivePermissions: permissions } } }];
          }
          if (apiPath === '/api/integrations/status') {
            return [{ result: { status: 200, body: { geminiExtractionReady: false, statusSummary: 'Local only.' } } }];
          }
          if (apiPath === '/api/account/appearance') {
            return [{ result: { status: 200, body: { mode: 'light', color: 'blue' } } }];
          }
          if (apiPath === '/api/locks/modify') {
            return [{ result: { status: 200, body: { isHeldByCurrentSession: true, leaseId: 'lease-id', fencingVersion: 1 } } }];
          }
          if (apiPath === '/api/jobs/job-id/line-items' && method === 'POST') {
            lineItemRequest = body;
            return [{ result: { status: 201, body: {} } }];
          }
          if (apiPath === '/api/locks/release') {
            return [{ result: { status: 200, body: {} } }];
          }
          throw new Error(`Unexpected API request: ${apiPath}`);
        }
        return [{
          result: {
            mode: 'light',
            values: {
              surface: '#fff', 'on-surface': '#111', primary: '#2255aa',
              'on-primary': '#fff', outline: '#777', 'surface-container': '#eee'
            }
          }
        }];
      }
    }
  };
  const context = {
    chrome,
    document: {
      getElementById: getElement,
      createElement: tagName => new Element(tagName),
      documentElement: { style: { setProperty() {} }, dataset: {}, removeAttribute() {} }
    },
    location: { href: 'https://lavari.com.au/' },
    getComputedStyle: () => ({ display: 'block', visibility: 'visible', opacity: '1' }),
    Option: class { constructor(text, value) { this.text = text; this.value = value; } },
    URL,
    CSS: { supports: () => true },
    matchMedia: () => ({ matches: false, addEventListener() {} }),
    crypto: require('node:crypto'),
    confirm: () => true,
    navigator: { locks: { request: async (_name, _options, callback) => callback({}) } },
    setTimeout,
    clearTimeout,
    LavariExtensionCore: core,
    LavariExtensionConfig: config
  };

  vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'popup.js'), 'utf8'), context);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(getElement('image-urls').disabled, true);
  getElement('line-form').listeners.submit({ preventDefault() {} });
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual([...lineItemRequest.sourceImageUrls], []);
});

test('Product form captures price and ARIA-labelled enhanced select, refreshes on change, and excludes sensitive forms', async () => {
  const elements = new Map();
  const getElement = id => {
    if (!elements.has(id)) elements.set(id, new Element());
    return elements.get(id);
  };
  const saved = {
    session: 'extension-globewest',
    clients: [{ id: 'client-id', name: 'Client' }],
    jobs: [{ id: 'job-id', name: 'Job', currency: 'AUD' }],
    clientId: 'client-id',
    jobId: 'job-id',
    values: {
      source: '',
      prompt: 'Extract the active displayed price and all currently selected product options (size, colour, material, finish, frame, fabric, and similar choices) as separate custom attributes with their visible labels and selected values.',
      title: '',
      description: '',
      attributes: [],
      currency: 'AUD',
      rrp: '0.00',
      notes: ''
    }
  };
  const captureRequests = [];
  const permissions = {
    clients: 1, jobs: 2, job_line_items: 2, supplier_capture: 2, llm_administration: 1
  };
  const text = value => ({ nodeType: 3, nodeValue: value });
  const domNode = (tagName, childNodes = [], attributes = {}) => {
    const node = {
      nodeType: 1,
      tagName: tagName.toUpperCase(),
      childNodes,
      textContent: childNodes.map(child => child.nodeType === 3 ? child.nodeValue : child.textContent || '').join(''),
      hidden: false,
      checked: false,
      disabled: false,
      labels: [],
      parentElement: null,
      hasAttribute: name => Object.hasOwn(attributes, name),
      getAttribute: name => attributes[name] ?? null,
      closest: () => null,
      querySelector: () => null,
      querySelectorAll: () => []
    };
    for (const child of childNodes) if (child.nodeType === 1) child.parentElement = node;
    return node;
  };

  const sizeLabel = domNode('span', [text('Size')], { id: 'option-label-size-568' });
  const placeholderOpt = domNode('option', [text('Choose an Option...')]);
  const smallOpt = domNode('option', [text('W2000 x D3000mm')]);
  const largeOpt = domNode('option', [text('W3000 x D4000mm')]);
  const select = domNode('select', [placeholderOpt, smallOpt, largeOpt], { 'aria-hidden': 'true' });
  select.selectedOptions = [placeholderOpt];
  const combobox = domNode('span', [text('Choose an Option...')], { role: 'combobox' });
  const listbox = domNode('div', [select, combobox], { role: 'listbox', 'aria-labelledby': 'option-label-size-568' });
  listbox.querySelector = selector => selector.includes('combobox') ? combobox : null;
  select.closest = () => listbox;
  const priceText = text('$1,860.00');
  const priceSpan = domNode('span', [priceText]);
  const productForm = domNode('form', [sizeLabel, listbox, domNode('div', [priceSpan])], { id: 'product_addtocart_form' });
  productForm.querySelectorAll = () => [select];

  const passwordInput = domNode('input', [], { type: 'password', value: 'secret-pass' });
  const loginForm = domNode('form', [domNode('p', [text('Private login text')]), passwordInput], { id: 'login-form' });
  loginForm.querySelector = selector => selector.includes('password') ? passwordInput : null;

  const chrome = {
    storage: { session: { get: async () => ({ draft: saved }), set: async () => {} } },
    permissions: { contains: async () => true },
    tabs: {
      query: async query => query?.active
        ? [{ id: 2, url: 'https://www.globewest.com.au/tepih-everest-rug-wheat-rug-tep-ever' }]
        : [{ id: 1, url: 'https://lavari.com.au/' }]
    },
    scripting: {
      executeScript: async ({ func, args }) => {
        if (func.name === 'captureSupplierPage') return [{ result: func(...args) }];
        if (func.name === 'callOnApp') {
          const [, apiPath, method, body] = args;
          if (apiPath === '/api/auth/me') return [{ result: { status: 200, body: { displayName: 'Test User', effectivePermissions: permissions } } }];
          if (apiPath === '/api/integrations/status') return [{ result: { status: 200, body: { geminiExtractionReady: true, statusSummary: 'Gemini ready.' } } }];
          if (apiPath === '/api/account/appearance') return [{ result: { status: 200, body: { mode: 'light', color: 'blue' } } }];
          if (apiPath === '/api/integrations/supplier-capture' && method === 'POST') {
            captureRequests.push(body);
            return [{
              result: {
                status: 200,
                body: { providerName: 'Gemini', extractedJson: JSON.stringify({ name: 'Tepih Everest Rug - Wheat', requiresUserReview: true }) }
              }
            }];
          }
          throw new Error(`Unexpected API request: ${apiPath}`);
        }
        return [{ result: { mode: 'light', values: { surface: '#fff', 'on-surface': '#111', primary: '#2255aa', 'on-primary': '#fff', outline: '#777', 'surface-container': '#eee' } } }];
      }
    }
  };
  const context = {
    chrome,
    document: {
      getElementById: id => id === 'option-label-size-568' ? sizeLabel : getElement(id),
      createElement: tagName => new Element(tagName),
      documentElement: { style: { setProperty() {} }, dataset: {}, removeAttribute() {} },
      body: domNode('body', [domNode('main', [domNode('h1', [text('Tepih Everest Rug - Wheat')]), productForm, loginForm])])
    },
    location: { href: 'https://www.globewest.com.au/tepih-everest-rug-wheat-rug-tep-ever' },
    getComputedStyle: () => ({ display: 'block', visibility: 'visible', opacity: '1' }),
    Option: class { constructor(t, v) { this.text = t; this.value = v; } },
    URL,
    CSS: { supports: () => true },
    matchMedia: () => ({ matches: false, addEventListener() {} }),
    crypto: require('node:crypto'),
    confirm: () => true,
    navigator: { locks: { request: async (_name, _options, callback) => callback({}) } },
    setTimeout,
    clearTimeout,
    LavariExtensionCore: core,
    LavariExtensionConfig: config
  };

  vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'popup.js'), 'utf8'), context);
  await new Promise(resolve => setImmediate(resolve));

  // Legacy default prompt should be cleared so textarea is blank
  assert.equal(getElement('prompt').value, '');

  // Before selecting a size, placeholder option must not be captured as a selected option
  await getElement('analyze-gemini').listeners.click();
  assert.equal(captureRequests[0].prompt, null);
  assert.match(captureRequests[0].pageTextContent, /\$1,860\.00/);
  assert.doesNotMatch(captureRequests[0].pageTextContent, /Selected product option: Size/);
  assert.doesNotMatch(captureRequests[0].pageTextContent, /Private login text|secret-pass/);

  // User changes size on the page to W3000 x D4000mm and price updates to $3,730.00
  select.selectedOptions = [largeOpt];
  priceText.nodeValue = '$3,730.00';
  await getElement('analyze-gemini').listeners.click();
  assert.match(captureRequests[1].pageTextContent, /\$3,730\.00/);
  assert.match(captureRequests[1].pageTextContent, /Selected product option: Size<\/dt><dd>W3000 x D4000mm<\/dd>/);
});
