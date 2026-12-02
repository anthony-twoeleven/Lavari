// Lavari browser-side API fetch adapter, timezone detection, file download & dirty-navigation guard.
window.lavariInterop = {
  csrfToken: null,
  editingSessionId: null,

  appearanceMode: 'system',
  appearanceColor: 'lavender',
  colorSchemeQuery: window.matchMedia('(prefers-color-scheme: dark)'),
  setAppearance(mode, color) {
    this.appearanceMode = mode;
    this.appearanceColor = color;
    document.documentElement.dataset.theme = mode === 'system'
      ? (this.colorSchemeQuery.matches ? 'dark' : 'light')
      : mode;
    document.documentElement.dataset.color = color;
  },

  openDialog(element) {
    if (!element) return;
    if (element.classList.contains('lv-dialog')) {
      element.oncancel = event => event.preventDefault();
    }
    if (!element.open) element.showModal();
  },

  closeDialog(element) {
    if (!element) return;
    if (element.open) element.close();
  },

  setCsrfToken(token) {
    this.csrfToken = token || null;
  },

  setEditingSession(sessionId) {
    this.editingSessionId = sessionId || null;
  },

  getBrowserTimeZone() {
    try {
      return Intl.DateTimeFormat().resolvedOptions().timeZone || null;
    } catch {
      return null;
    }
  },

  async fetchJson(method, url, bodyJson) {
    const headers = { 'Accept': 'application/json' };
    if (bodyJson !== null && bodyJson !== undefined) {
      headers['Content-Type'] = 'application/json';
    }
    if (this.csrfToken) {
      headers['X-CSRF-TOKEN'] = this.csrfToken;
    }
    if (this.editingSessionId) {
      headers['X-Editing-Session'] = this.editingSessionId;
    }

    const resp = await fetch(url, {
      method,
      credentials: 'same-origin',
      headers,
      body: bodyJson !== null && bodyJson !== undefined ? bodyJson : undefined
    });

    const text = await resp.text();
    return new Blob([JSON.stringify({
      status: resp.status,
      ok: resp.ok,
      body: text
    })], { type: 'application/json' });
  },

  receiptCameraStream: null,
  receiptCameraPhoto: null,
  receiptCameraGeneration: 0,

  async startReceiptCamera(video) {
    this.resetReceiptCamera();
    const generation = this.receiptCameraGeneration;
    if (!window.isSecureContext || !navigator.mediaDevices?.getUserMedia) {
      return 'Camera access requires HTTPS or localhost in a supported browser. You can still choose a photo.';
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia({
        audio: false, video: { facingMode: { ideal: 'environment' } }
      });
      if (generation !== this.receiptCameraGeneration || !video.isConnected) {
        stream.getTracks().forEach(track => track.stop());
        return null;
      }
      this.receiptCameraStream = stream;
      video.srcObject = stream;
      await video.play();
      return null;
    } catch (error) {
      if (generation !== this.receiptCameraGeneration) return null;
      this.resetReceiptCamera();
      if (error.name === 'NotAllowedError') return 'Camera access was denied. Allow it in your browser settings or choose a photo.';
      if (error.name === 'NotFoundError') return 'No camera was found. Choose an existing photo instead.';
      return 'The camera could not be opened. Check whether another app is using it, or choose a photo.';
    }
  },

  async takeReceiptPhoto(video, canvas) {
    if (!this.receiptCameraStream || !video.videoWidth || !video.videoHeight) return false;
    const generation = this.receiptCameraGeneration;
    const landscape = video.videoWidth >= video.videoHeight;
    const scale = Math.min(1, (landscape ? 1920 : 1080) / video.videoWidth,
      (landscape ? 1080 : 1920) / video.videoHeight);
    canvas.width = Math.max(1, Math.floor(video.videoWidth * scale));
    canvas.height = Math.max(1, Math.floor(video.videoHeight * scale));
    canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
    const photo = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.92));
    if (!photo || generation !== this.receiptCameraGeneration) return false;
    this.resetReceiptCamera();
    video.srcObject = null;
    this.receiptCameraPhoto = photo;
    return true;
  },

  resetReceiptCamera() {
    this.receiptCameraGeneration++;
    this.receiptCameraStream?.getTracks().forEach(track => track.stop());
    this.receiptCameraStream = null;
    this.receiptCameraPhoto = null;
  },

  async uploadReceiptPhoto(url, fields) {
    if (!this.receiptCameraPhoto) throw new Error('No receipt photo is available.');
    return this.uploadBlob(url, fields, 'receipt.jpg', this.receiptCameraPhoto);
  },

  async uploadFile(url, fields, fileName, contentType, base64Bytes) {
    const bin = atob(base64Bytes);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) {
      bytes[i] = bin.charCodeAt(i);
    }
    const blob = new Blob([bytes], { type: contentType || 'application/octet-stream' });
    return this.uploadBlob(url, fields, fileName, blob);
  },

  async uploadBlob(url, fields, fileName, blob) {
    const form = new FormData();
    form.append('file', blob, fileName || 'upload.jpg');
    if (fields) {
      for (const [k, v] of Object.entries(fields)) {
        if (v !== null && v !== undefined) {
          form.append(k, String(v));
        }
      }
    }

    const headers = {};
    if (this.csrfToken) headers['X-CSRF-TOKEN'] = this.csrfToken;
    if (this.editingSessionId) headers['X-Editing-Session'] = this.editingSessionId;

    const resp = await fetch(url, {
      method: 'POST',
      credentials: 'same-origin',
      headers,
      body: form
    });
    const text = await resp.text();
    return { status: resp.status, ok: resp.ok, body: text };
  },

  downloadUrl(url) {
    const a = document.createElement('a');
    a.href = url;
    a.rel = 'noopener';
    document.body.appendChild(a);
    a.click();
    a.remove();
  },

  setDirtyGuard(isDirty) {
    if (isDirty) {
      window.onbeforeunload = (e) => {
        e.preventDefault();
        e.returnValue = '';
      };

    } else {
      window.onbeforeunload = null;
    }
  },

  moodBoard: {
    stages: new WeakMap(),
    editors: new WeakMap(),

    cssFontFamily(family) {
      switch (family) {
        case 'Serif': return "Georgia, 'Times New Roman', serif";
        case 'Display': return "'Playfair Display', Garamond, Georgia, serif";
        case 'Mono': return "'Cascadia Code', Consolas, 'Courier New', monospace";
        default: return "'Segoe UI', Inter, system-ui, -apple-system, sans-serif";
      }
    },

    attachStage(stageEl, dotNetRef, canvasWidth, canvasHeight) {
      if (!stageEl) return;
      this.detachStage(stageEl);

      const state = {
        dotNetRef,
        canvasWidth: Math.max(400, Number(canvasWidth) || 1600),
        canvasHeight: Math.max(300, Number(canvasHeight) || 900),
        drag: null
      };

      const onPointerDown = (e) => {
        if (e.button !== 0) return;
        if (stageEl.dataset.mbEditable !== 'true') return;

        // 1. Crop handle or crop frame drag
        const cropHandle = e.target.closest('[data-mb-crop-handle]');
        if (cropHandle) {
          const overlay = cropHandle.closest('[data-mb-crop-overlay]');
          const frame = overlay?.querySelector('[data-mb-crop-frame]');
          if (!overlay || !frame) return;
          e.preventDefault();
          e.stopPropagation();

          const rotDeg = parseFloat(overlay.dataset.mbCropRot || '0') || 0;
          const cx = parseFloat(overlay.dataset.mbCropX || '0') || 0;
          const cy = parseFloat(overlay.dataset.mbCropY || '0') || 0;
          const cw = parseFloat(overlay.dataset.mbCropW || '1') || 1;
          const ch = parseFloat(overlay.dataset.mbCropH || '1') || 1;
          // Unrotated layout pixel dimensions of the full image overlay
          const fullPxW = overlay.offsetWidth || overlay.getBoundingClientRect().width;
          const fullPxH = overlay.offsetHeight || overlay.getBoundingClientRect().height;

          state.drag = {
            kind: 'crop',
            handle: cropHandle.dataset.mbCropHandle,
            overlay,
            frame,
            pointerId: e.pointerId,
            startClientX: e.clientX,
            startClientY: e.clientY,
            fullPxW: Math.max(1, fullPxW),
            fullPxH: Math.max(1, fullPxH),
            rotRad: rotDeg * Math.PI / 180,
            startCx: cx, startCy: cy, startCw: cw, startCh: ch,
            curCx: cx, curCy: cy, curCw: cw, curCh: ch,
            moved: false
          };
          cropHandle.setPointerCapture?.(e.pointerId);
          return;
        }

        // Ignore pointer-down inside an active inline rich-text editor so user can select text normally
        if (e.target.closest('[data-mb-rich-editor="true"]')) {
          return;
        }

        // 2. Rotate handle
        const rotateHandle = e.target.closest('[data-mb-handle="rotate"]');
        if (rotateHandle) {
          const itemEl = rotateHandle.closest('[data-mb-el-id]');
          if (!itemEl) return;
          e.preventDefault();
          e.stopPropagation();

          const itemRect = itemEl.getBoundingClientRect();
          const centerX = itemRect.left + itemRect.width / 2;
          const centerY = itemRect.top + itemRect.height / 2;
          const x = parseFloat(itemEl.dataset.mbX || '0') || 0;
          const y = parseFloat(itemEl.dataset.mbY || '0') || 0;
          const w = parseFloat(itemEl.dataset.mbW || '100') || 100;
          const h = parseFloat(itemEl.dataset.mbH || '100') || 100;
          const rot = parseFloat(itemEl.dataset.mbRot || '0') || 0;

          state.drag = {
            kind: 'rotate',
            id: itemEl.dataset.mbElId,
            itemEl,
            badgeEl: itemEl.querySelector('.lv-canvas-rot-readout'),
            pointerId: e.pointerId,
            centerX,
            centerY,
            x, y, w, h,
            curRot: rot,
            moved: false
          };
          rotateHandle.setPointerCapture?.(e.pointerId);
          return;
        }

        // 3. Resize handle
        const resizeHandle = e.target.closest('[data-mb-handle]');
        if (resizeHandle && resizeHandle.dataset.mbHandle !== 'move') {
          const itemEl = resizeHandle.closest('[data-mb-el-id]');
          if (!itemEl) return;
          e.preventDefault();
          e.stopPropagation();

          const stageRect = stageEl.getBoundingClientRect();
          const x = parseFloat(itemEl.dataset.mbX || '0') || 0;
          const y = parseFloat(itemEl.dataset.mbY || '0') || 0;
          const w = parseFloat(itemEl.dataset.mbW || '100') || 100;
          const h = parseFloat(itemEl.dataset.mbH || '100') || 100;
          const rot = parseFloat(itemEl.dataset.mbRot || '0') || 0;
          const isImage = itemEl.dataset.mbType === 'Image';

          state.drag = {
            kind: 'resize',
            handle: resizeHandle.dataset.mbHandle,
            id: itemEl.dataset.mbElId,
            itemEl,
            isImage,
            pointerId: e.pointerId,
            startClientX: e.clientX,
            startClientY: e.clientY,
            scaleX: state.canvasWidth / Math.max(1, stageRect.width),
            scaleY: state.canvasHeight / Math.max(1, stageRect.height),
            startX: x, startY: y, startW: w, startH: h,
            startRot: rot,
            rotRad: rot * Math.PI / 180,
            curX: x, curY: y, curW: w, curH: h,
            moved: false
          };
          resizeHandle.setPointerCapture?.(e.pointerId);
          return;
        }

        // 4. Move element (on body or dedicated move handle)
        const itemEl = e.target.closest('[data-mb-el-id]');
        if (!itemEl || itemEl.dataset.mbCropping === 'true') return;

        const stageRect = stageEl.getBoundingClientRect();
        const x = parseFloat(itemEl.dataset.mbX || '0') || 0;
        const y = parseFloat(itemEl.dataset.mbY || '0') || 0;
        const w = parseFloat(itemEl.dataset.mbW || '100') || 100;
        const h = parseFloat(itemEl.dataset.mbH || '100') || 100;
        const rot = parseFloat(itemEl.dataset.mbRot || '0') || 0;

        state.drag = {
          kind: 'move',
          id: itemEl.dataset.mbElId,
          itemEl,
          pointerId: e.pointerId,
          startClientX: e.clientX,
          startClientY: e.clientY,
          scaleX: state.canvasWidth / Math.max(1, stageRect.width),
          scaleY: state.canvasHeight / Math.max(1, stageRect.height),
          startX: x, startY: y, startW: w, startH: h,
          startRot: rot,
          curX: x, curY: y,
          moved: false
        };
      };

      const onPointerMove = (e) => {
        const d = state.drag;
        if (!d || e.pointerId !== d.pointerId) return;

        if (d.kind === 'move') {
          const dxPx = e.clientX - d.startClientX;
          const dyPx = e.clientY - d.startClientY;
          if (!d.moved && Math.hypot(dxPx, dyPx) < 3) return;
          if (!d.moved) {
            d.moved = true;
            d.itemEl.setPointerCapture?.(e.pointerId);
            d.itemEl.classList.add('lv-canvas-dragging');
          }
          e.preventDefault();
          d.curX = Math.round((d.startX + dxPx * d.scaleX) * 10) / 10;
          d.curY = Math.round((d.startY + dyPx * d.scaleY) * 10) / 10;
          d.itemEl.style.left = `${(d.curX / state.canvasWidth * 100).toFixed(4)}%`;
          d.itemEl.style.top = `${(d.curY / state.canvasHeight * 100).toFixed(4)}%`;
        } else if (d.kind === 'rotate') {
          d.moved = true;
          e.preventDefault();
          let deg = Math.atan2(e.clientY - d.centerY, e.clientX - d.centerX) * 180 / Math.PI + 90;
          deg = ((deg % 360) + 360) % 360;
          if (e.shiftKey) {
            deg = Math.round(deg / 15) * 15;
            if (deg >= 360) deg = 0;
          } else {
            deg = Math.round(deg * 10) / 10;
          }
          d.curRot = deg;
          d.itemEl.style.transform = `rotate(${deg}deg)`;
          if (d.badgeEl) {
            d.badgeEl.textContent = `${Math.round(deg)}°`;
            d.badgeEl.style.display = 'inline-block';
          }
        } else if (d.kind === 'resize') {
          d.moved = true;
          e.preventDefault();
          const dxCanvas = (e.clientX - d.startClientX) * d.scaleX;
          const dyCanvas = (e.clientY - d.startClientY) * d.scaleY;
          const cos = Math.cos(d.rotRad);
          const sin = Math.sin(d.rotRad);
          // Rotate canvas delta into element's local unrotated axes
          const localDx = dxCanvas * cos + dyCanvas * sin;
          const localDy = -dxCanvas * sin + dyCanvas * cos;

          const minSize = 24;
          const hasW = d.handle.includes('w');
          const hasE = d.handle.includes('e');
          const hasN = d.handle.includes('n');
          const hasS = d.handle.includes('s');
          const isCorner = (hasW || hasE) && (hasN || hasS);

          let newW = d.startW;
          let newH = d.startH;
          if (hasE) newW = Math.max(minSize, d.startW + localDx);
          if (hasW) newW = Math.max(minSize, d.startW - localDx);
          if (hasS) newH = Math.max(minSize, d.startH + localDy);
          if (hasN) newH = Math.max(minSize, d.startH - localDy);

          if (isCorner && d.isImage && !e.shiftKey && d.startW > 0 && d.startH > 0) {
            const aspect = d.startW / d.startH;
            const scaleW = newW / d.startW;
            const scaleH = newH / d.startH;
            if (Math.abs(scaleW - 1) >= Math.abs(scaleH - 1)) {
              newH = Math.max(minSize, newW / aspect);
              newW = newH * aspect;
            } else {
              newW = Math.max(minSize, newH * aspect);
              newH = newW / aspect;
            }
          }

          const dW = newW - d.startW;
          const dH = newH - d.startH;
          const dLocalCx = (hasE ? dW / 2 : 0) - (hasW ? dW / 2 : 0);
          const dLocalCy = (hasS ? dH / 2 : 0) - (hasN ? dH / 2 : 0);

          const dWorldCx = dLocalCx * cos - dLocalCy * sin;
          const dWorldCy = dLocalCx * sin + dLocalCy * cos;

          const startCenterX = d.startX + d.startW / 2;
          const startCenterY = d.startY + d.startH / 2;
          const newCenterX = startCenterX + dWorldCx;
          const newCenterY = startCenterY + dWorldCy;

          d.curW = Math.round(newW * 10) / 10;
          d.curH = Math.round(newH * 10) / 10;
          d.curX = Math.round((newCenterX - d.curW / 2) * 10) / 10;
          d.curY = Math.round((newCenterY - d.curH / 2) * 10) / 10;

          d.itemEl.style.left = `${(d.curX / state.canvasWidth * 100).toFixed(4)}%`;
          d.itemEl.style.top = `${(d.curY / state.canvasHeight * 100).toFixed(4)}%`;
          d.itemEl.style.width = `${(d.curW / state.canvasWidth * 100).toFixed(4)}%`;
          d.itemEl.style.height = `${(d.curH / state.canvasHeight * 100).toFixed(4)}%`;
        } else if (d.kind === 'crop') {
          d.moved = true;
          e.preventDefault();
          const dxPx = e.clientX - d.startClientX;
          const dyPx = e.clientY - d.startClientY;
          const cos = Math.cos(d.rotRad);
          const sin = Math.sin(d.rotRad);
          const localDx = (dxPx * cos + dyPx * sin) / d.fullPxW;
          const localDy = (-dxPx * sin + dyPx * cos) / d.fullPxH;

          const minF = 0.05;
          let left = d.startCx;
          let top = d.startCy;
          let right = d.startCx + d.startCw;
          let bottom = d.startCy + d.startCh;

          if (d.handle === 'move') {
            left = Math.max(0, Math.min(1 - d.startCw, d.startCx + localDx));
            top = Math.max(0, Math.min(1 - d.startCh, d.startCy + localDy));
            right = left + d.startCw;
            bottom = top + d.startCh;
          } else {
            if (d.handle.includes('w')) left = Math.max(0, Math.min(right - minF, d.startCx + localDx));
            if (d.handle.includes('e')) right = Math.min(1, Math.max(left + minF, d.startCx + d.startCw + localDx));
            if (d.handle.includes('n')) top = Math.max(0, Math.min(bottom - minF, d.startCy + localDy));
            if (d.handle.includes('s')) bottom = Math.min(1, Math.max(top + minF, d.startCy + d.startCh + localDy));
          }

          d.curCx = Math.round(left * 10000) / 10000;
          d.curCy = Math.round(top * 10000) / 10000;
          d.curCw = Math.round((right - left) * 10000) / 10000;
          d.curCh = Math.round((bottom - top) * 10000) / 10000;

          d.frame.style.left = `${(d.curCx * 100).toFixed(3)}%`;
          d.frame.style.top = `${(d.curCy * 100).toFixed(3)}%`;
          d.frame.style.width = `${(d.curCw * 100).toFixed(3)}%`;
          d.frame.style.height = `${(d.curCh * 100).toFixed(3)}%`;
        }
      };

      const finishDrag = (e) => {
        const d = state.drag;
        if (!d || e.pointerId !== d.pointerId) return;
        state.drag = null;

        if (d.itemEl) {
          d.itemEl.classList.remove('lv-canvas-dragging');
        }
        if (d.badgeEl) {
          d.badgeEl.style.display = 'none';
        }
        if (!d.moved) return;

        if (d.kind === 'move') {
          state.dotNetRef.invokeMethodAsync('OnElementTransformCommitted', d.id, d.curX, d.curY, d.startW, d.startH, d.startRot);
        } else if (d.kind === 'resize') {
          state.dotNetRef.invokeMethodAsync('OnElementTransformCommitted', d.id, d.curX, d.curY, d.curW, d.curH, d.startRot);
        } else if (d.kind === 'rotate') {
          state.dotNetRef.invokeMethodAsync('OnElementTransformCommitted', d.id, d.x, d.y, d.w, d.h, d.curRot);
        } else if (d.kind === 'crop') {
          state.dotNetRef.invokeMethodAsync('OnCropDraftUpdated', d.curCx, d.curCy, d.curCw, d.curCh);
        }
      };

      stageEl.addEventListener('pointerdown', onPointerDown);
      window.addEventListener('pointermove', onPointerMove);
      window.addEventListener('pointerup', finishDrag);
      window.addEventListener('pointercancel', finishDrag);

      this.stages.set(stageEl, { onPointerDown, onPointerMove, finishDrag, state });
    },

    updateStageDimensions(stageEl, canvasWidth, canvasHeight) {
      const entry = this.stages.get(stageEl);
      if (entry) {
        entry.state.canvasWidth = Math.max(400, Number(canvasWidth) || 1600);
        entry.state.canvasHeight = Math.max(300, Number(canvasHeight) || 900);
      }
    },

    detachStage(stageEl) {
      const entry = this.stages.get(stageEl);
      if (!entry) return;
      stageEl.removeEventListener('pointerdown', entry.onPointerDown);
      window.removeEventListener('pointermove', entry.onPointerMove);
      window.removeEventListener('pointerup', entry.finishDrag);
      window.removeEventListener('pointercancel', entry.finishDrag);
      this.stages.delete(stageEl);
    },

    // --- Word-Processor Inline Rich Text Editor ---
    initRichEditor(editorEl, runsJson, defaultStyle, dotNetRef, elementId) {
      if (!editorEl) return;
      this.destroyRichEditor(editorEl);

      let runs = [];
      try {
        runs = JSON.parse(runsJson || '[]');
      } catch {
        runs = [];
      }
      if (!Array.isArray(runs) || runs.length === 0) {
        runs = [{
          text: '',
          bold: !!defaultStyle.bold,
          italic: !!defaultStyle.italic,
          underline: !!defaultStyle.underline,
          strikethrough: !!defaultStyle.strikethrough,
          fontSizePx: defaultStyle.fontSizePx,
          fontFamily: defaultStyle.fontFamily,
          textColorHex: defaultStyle.textColorHex,
          highlightColorHex: defaultStyle.highlightColorHex || null
        }];
      }

      this.renderRunsToEditor(editorEl, runs, defaultStyle);

      let syncTimer = null;
      const pushSync = () => {
        const extracted = this.extractRunsFromEditor(editorEl, defaultStyle);
        dotNetRef.invokeMethodAsync('OnRichTextEdited', elementId, extracted.textContent, JSON.stringify(extracted.runs));
      };

      const onInput = () => {
        clearTimeout(syncTimer);
        syncTimer = setTimeout(pushSync, 140);
      };

      const onBlur = () => {
        clearTimeout(syncTimer);
        pushSync();
      };

      const onPaste = (e) => {
        e.preventDefault();
        const plain = (e.clipboardData || window.clipboardData)?.getData('text/plain') ?? '';
        this.insertPlainTextAtCaret(editorEl, plain, defaultStyle);
        pushSync();
      };

      const onKeyDown = (e) => {
        if ((e.ctrlKey || e.metaKey) && !e.altKey) {
          const key = e.key.toLowerCase();
          if (key === 'b' || key === 'i' || key === 'u') {
            e.preventDefault();
            const cmd = key === 'b' ? 'bold' : key === 'i' ? 'italic' : 'underline';
            const res = this.applyRichFormat(editorEl, cmd, null, defaultStyle);
            if (res.appliedToSelection) {
              dotNetRef.invokeMethodAsync('OnRichTextEdited', elementId, res.textContent, JSON.stringify(res.runs));
            } else {
              dotNetRef.invokeMethodAsync('OnRichShortcutToggle', elementId, cmd);
            }
            return;
          }
        }
        if (e.key === 'Escape') {
          e.preventDefault();
          clearTimeout(syncTimer);
          pushSync();
          dotNetRef.invokeMethodAsync('OnFinishInlineTextEdit');
          return;
        }
        if (e.key === 'Enter') {
          e.preventDefault();
          this.insertPlainTextAtCaret(editorEl, '\n', defaultStyle);
          pushSync();
        }
      };

      const entry = { onInput, onBlur, onPaste, onKeyDown, onSelectionChange: null, savedSelection: null, defaultStyle, dotNetRef, elementId };

      const onSelectionChange = () => {
        const sel = this.getEditorSelectionOffsets(editorEl);
        if (sel) {
          entry.savedSelection = sel.start !== sel.end ? sel : null;
        }
      };
      entry.onSelectionChange = onSelectionChange;

      editorEl.addEventListener('input', onInput);
      editorEl.addEventListener('blur', onBlur);
      editorEl.addEventListener('paste', onPaste);
      editorEl.addEventListener('keydown', onKeyDown);
      document.addEventListener('selectionchange', onSelectionChange);

      this.editors.set(editorEl, entry);

      editorEl.focus();
      const fullText = this.extractRunsFromEditor(editorEl, defaultStyle).textContent;
      if (fullText === 'Double-click to edit text') {
        this.setEditorSelectionOffsets(editorEl, 0, fullText.length);
      } else {
        this.setEditorSelectionOffsets(editorEl, fullText.length, fullText.length);
      }
    },

    destroyRichEditor(editorEl) {
      const entry = this.editors.get(editorEl);
      if (!entry) return;
      editorEl.removeEventListener('input', entry.onInput);
      editorEl.removeEventListener('blur', entry.onBlur);
      editorEl.removeEventListener('paste', entry.onPaste);
      editorEl.removeEventListener('keydown', entry.onKeyDown);
      if (entry.onSelectionChange) {
        document.removeEventListener('selectionchange', entry.onSelectionChange);
      }
      this.editors.delete(editorEl);
    },

    commitRichEditor(editorEl, defaultStyle) {
      if (!editorEl) return null;
      const extracted = this.extractRunsFromEditor(editorEl, defaultStyle);
      return {
        textContent: extracted.textContent,
        runsJson: JSON.stringify(extracted.runs)
      };
    },

    syncRichEditorContent(editorEl, runsJson, defaultStyle) {
      if (!editorEl) return;
      const sel = this.getEditorSelectionOffsets(editorEl);
      let runs = [];
      try {
        runs = JSON.parse(runsJson || '[]');
      } catch {
        runs = [];
      }
      this.renderRunsToEditor(editorEl, runs, defaultStyle);
      if (sel) {
        const maxLen = this.getEditorPlainTextLength(editorEl);
        this.setEditorSelectionOffsets(editorEl, Math.min(sel.start, maxLen), Math.min(sel.end, maxLen));
      }
    },

    renderRunsToEditor(editorEl, runs, defaultStyle) {
      while (editorEl.firstChild) {
        editorEl.removeChild(editorEl.firstChild);
      }

      const merged = this.mergeRuns(runs);
      for (const run of merged) {
        const span = document.createElement('span');
        this.applyRunStyleToSpan(span, run, defaultStyle);
        const text = (run.text ?? '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
        const parts = text.split('\n');
        for (let i = 0; i < parts.length; i++) {
          if (i > 0) {
            span.appendChild(document.createElement('br'));
          }
          if (parts[i].length > 0) {
            span.appendChild(document.createTextNode(parts[i]));
          }
        }
        if (span.childNodes.length === 0) {
          span.appendChild(document.createTextNode(''));
        }
        editorEl.appendChild(span);
      }

      // Ensure trailing newline is visually reachable by the caret
      const fullText = merged.map(r => r.text ?? '').join('');
      if (fullText.endsWith('\n') || fullText.length === 0) {
        const sentinel = document.createElement('br');
        sentinel.dataset.mbSentinel = 'true';
        editorEl.appendChild(sentinel);
      }
    },

    applyRunStyleToSpan(span, run, defaultStyle) {
      const fontSizePx = run.fontSizePx || defaultStyle.fontSizePx || 28;
      const fontFamily = run.fontFamily || defaultStyle.fontFamily || 'Sans';
      const color = run.textColorHex || defaultStyle.textColorHex || '#1F1B16';
      const highlight = run.highlightColorHex || null;

      span.dataset.mbBold = run.bold ? '1' : '0';
      span.dataset.mbItalic = run.italic ? '1' : '0';
      span.dataset.mbUnderline = run.underline ? '1' : '0';
      span.dataset.mbStrike = run.strikethrough ? '1' : '0';
      span.dataset.mbSize = String(fontSizePx);
      span.dataset.mbFamily = fontFamily;
      span.dataset.mbColor = color;
      span.dataset.mbHighlight = highlight || '';

      span.style.fontWeight = run.bold ? '700' : '400';
      span.style.fontStyle = run.italic ? 'italic' : 'normal';
      const decos = [];
      if (run.underline) decos.push('underline');
      if (run.strikethrough) decos.push('line-through');
      span.style.textDecoration = decos.length ? decos.join(' ') : 'none';
      span.style.setProperty('--run-font-px', String(fontSizePx));
      span.style.fontSize = 'calc(var(--run-font-px) * 100cqw / var(--canvas-w))';
      span.style.fontFamily = this.cssFontFamily(fontFamily);
      span.style.color = color;
      span.style.backgroundColor = highlight || 'transparent';
      if (highlight) {
        span.style.borderRadius = '2px';
        span.style.padding = '0 2px';
      }
    },

    readStyleFromElement(node, defaultStyle) {
      let el = node?.nodeType === Node.TEXT_NODE ? node.parentElement : node;
      while (el && el.dataset && el.dataset.mbBold === undefined && el.dataset.mbRichEditor !== 'true') {
        el = el.parentElement;
      }
      if (el && el.dataset && el.dataset.mbBold !== undefined) {
        return {
          bold: el.dataset.mbBold === '1',
          italic: el.dataset.mbItalic === '1',
          underline: el.dataset.mbUnderline === '1',
          strikethrough: el.dataset.mbStrike === '1',
          fontSizePx: parseInt(el.dataset.mbSize || String(defaultStyle.fontSizePx || 28), 10) || 28,
          fontFamily: el.dataset.mbFamily || defaultStyle.fontFamily || 'Sans',
          textColorHex: el.dataset.mbColor || defaultStyle.textColorHex || '#1F1B16',
          highlightColorHex: el.dataset.mbHighlight || null
        };
      }
      return {
        bold: !!defaultStyle.bold,
        italic: !!defaultStyle.italic,
        underline: !!defaultStyle.underline,
        strikethrough: !!defaultStyle.strikethrough,
        fontSizePx: defaultStyle.fontSizePx || 28,
        fontFamily: defaultStyle.fontFamily || 'Sans',
        textColorHex: defaultStyle.textColorHex || '#1F1B16',
        highlightColorHex: defaultStyle.highlightColorHex || null
      };
    },

    extractRunsFromEditor(editorEl, defaultStyle) {
      const runs = [];
      const walk = (node, isRootBlock) => {
        if (node.nodeType === Node.TEXT_NODE) {
          const val = node.nodeValue || '';
          if (val.length > 0) {
            const st = this.readStyleFromElement(node, defaultStyle);
            runs.push({ text: val, ...st });
          }
          return;
        }
        if (node.nodeType !== Node.ELEMENT_NODE) return;
        const tag = node.tagName;
        if (tag === 'BR') {
          if (node.dataset?.mbSentinel === 'true') return;
          const st = this.readStyleFromElement(node.parentElement, defaultStyle);
          runs.push({ text: '\n', ...st });
          return;
        }
        const isBlock = (tag === 'DIV' || tag === 'P') && !isRootBlock;
        if (isBlock && runs.length > 0) {
          const prev = runs[runs.length - 1];
          if (!prev.text.endsWith('\n')) {
            runs.push({ text: '\n', ...this.readStyleFromElement(node, defaultStyle) });
          }
        }
        for (const child of node.childNodes) {
          walk(child, false);
        }
      };
      walk(editorEl, true);
      const merged = this.mergeRuns(runs);
      const textContent = merged.map(r => r.text).join('');
      return { textContent, runs: merged };
    },

    mergeRuns(runs) {
      const out = [];
      for (const r of runs) {
        const text = r.text ?? '';
        if (text.length === 0) continue;
        const norm = {
          text,
          bold: !!r.bold,
          italic: !!r.italic,
          underline: !!r.underline,
          strikethrough: !!r.strikethrough,
          fontSizePx: r.fontSizePx ? Number(r.fontSizePx) : null,
          fontFamily: r.fontFamily || null,
          textColorHex: r.textColorHex || null,
          highlightColorHex: r.highlightColorHex || null
        };
        const prev = out[out.length - 1];
        if (prev &&
            prev.bold === norm.bold &&
            prev.italic === norm.italic &&
            prev.underline === norm.underline &&
            prev.strikethrough === norm.strikethrough &&
            prev.fontSizePx === norm.fontSizePx &&
            prev.fontFamily === norm.fontFamily &&
            prev.textColorHex === norm.textColorHex &&
            prev.highlightColorHex === norm.highlightColorHex) {
          prev.text += norm.text;
        } else {
          out.push(norm);
        }
      }
      return out;
    },

    getEditorPlainTextLength(editorEl) {
      let len = 0;
      const walk = (node) => {
        if (node.nodeType === Node.TEXT_NODE) {
          len += (node.nodeValue || '').length;
        } else if (node.nodeType === Node.ELEMENT_NODE) {
          if (node.tagName === 'BR') {
            if (node.dataset?.mbSentinel !== 'true') len += 1;
            return;
          }
          for (const child of node.childNodes) walk(child);
        }
      };
      walk(editorEl);
      return len;
    },

    getEditorSelectionOffsets(editorEl) {
      const sel = window.getSelection();
      if (!sel || sel.rangeCount === 0) return null;
      const range = sel.getRangeAt(0);
      if (!editorEl.contains(range.startContainer) || !editorEl.contains(range.endContainer)) {
        return null;
      }

      const measureTo = (targetContainer, targetOffset) => {
        let total = 0;
        let done = false;
        const walk = (node) => {
          if (done) return;
          if (node === targetContainer) {
            if (node.nodeType === Node.TEXT_NODE) {
              total += targetOffset;
            } else {
              for (let i = 0; i < targetOffset && i < node.childNodes.length; i++) {
                walk(node.childNodes[i]);
              }
            }
            done = true;
            return;
          }
          if (node.nodeType === Node.TEXT_NODE) {
            total += (node.nodeValue || '').length;
          } else if (node.nodeType === Node.ELEMENT_NODE) {
            if (node.tagName === 'BR') {
              if (node.dataset?.mbSentinel !== 'true') total += 1;
              return;
            }
            for (const child of node.childNodes) {
              walk(child);
              if (done) return;
            }
          }
        };
        walk(editorEl);
        return total;
      };

      const start = measureTo(range.startContainer, range.startOffset);
      const end = measureTo(range.endContainer, range.endOffset);
      return { start: Math.min(start, end), end: Math.max(start, end) };
    },

    setEditorSelectionOffsets(editorEl, startOffset, endOffset) {
      const resolvePoint = (target) => {
        let pos = 0;
        let found = null;
        const walk = (node) => {
          if (found) return;
          if (node.nodeType === Node.TEXT_NODE) {
            const len = (node.nodeValue || '').length;
            if (target <= pos + len) {
              found = { node, offset: Math.max(0, target - pos) };
              return;
            }
            pos += len;
          } else if (node.nodeType === Node.ELEMENT_NODE) {
            if (node.tagName === 'BR') {
              if (node.dataset?.mbSentinel === 'true') return;
              const parent = node.parentNode;
              const idx = Array.prototype.indexOf.call(parent.childNodes, node);
              if (target <= pos) {
                found = { node: parent, offset: idx };
                return;
              }
              pos += 1;
              if (target === pos) {
                found = { node: parent, offset: idx + 1 };
                return;
              }
              return;
            }
            for (const child of node.childNodes) {
              walk(child);
              if (found) return;
            }
          }
        };
        walk(editorEl);
        return found || { node: editorEl, offset: editorEl.childNodes.length };
      };

      const s = resolvePoint(startOffset);
      const e = resolvePoint(endOffset);
      const sel = window.getSelection();
      if (!sel) return;
      const range = document.createRange();
      try {
        range.setStart(s.node, s.offset);
        range.setEnd(e.node, e.offset);
        sel.removeAllRanges();
        sel.addRange(range);
      } catch {
        // Ignore if DOM range cannot be placed
      }
    },

    insertPlainTextAtCaret(editorEl, text, defaultStyle) {
      const clean = (text ?? '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
      const sel = this.getEditorSelectionOffsets(editorEl);
      const extracted = this.extractRunsFromEditor(editorEl, defaultStyle);
      const len = extracted.textContent.length;
      const start = sel ? sel.start : len;
      const end = sel ? sel.end : len;

      const updatedRuns = this.spliceRunsText(extracted.runs, start, end, clean, defaultStyle);
      this.renderRunsToEditor(editorEl, updatedRuns, defaultStyle);
      const newCaret = start + clean.length;
      this.setEditorSelectionOffsets(editorEl, newCaret, newCaret);
    },

    spliceRunsText(runs, start, end, insertText, defaultStyle) {
      const split = [];
      let pos = 0;
      let caretStyle = {
        bold: !!defaultStyle.bold,
        italic: !!defaultStyle.italic,
        underline: !!defaultStyle.underline,
        strikethrough: !!defaultStyle.strikethrough,
        fontSizePx: defaultStyle.fontSizePx || 28,
        fontFamily: defaultStyle.fontFamily || 'Sans',
        textColorHex: defaultStyle.textColorHex || '#1F1B16',
        highlightColorHex: defaultStyle.highlightColorHex || null
      };

      for (const run of runs) {
        const rLen = run.text.length;
        const rStart = pos;
        const rEnd = pos + rLen;

        if (start >= rStart && start <= rEnd) {
          caretStyle = { ...run };
          delete caretStyle.text;
        }

        if (rEnd <= start || rStart >= end) {
          split.push(run);
        } else {
          if (rStart < start) {
            split.push({ ...run, text: run.text.slice(0, start - rStart) });
          }
          if (rEnd > end) {
            split.push({ ...run, text: run.text.slice(end - rStart) });
          }
        }
        pos = rEnd;
      }

      if (insertText.length > 0) {
        const result = [];
        let cursor = 0;
        let inserted = false;
        for (const run of split) {
          if (!inserted && cursor === start) {
            result.push({ text: insertText, ...caretStyle });
            inserted = true;
          }
          result.push(run);
          cursor += run.text.length;
        }
        if (!inserted) {
          result.push({ text: insertText, ...caretStyle });
        }
        return this.mergeRuns(result);
      }

      return this.mergeRuns(split);
    },

    applyRichFormat(editorEl, command, value, defaultStyle) {
      if (!editorEl) return { appliedToSelection: false };
      const entry = this.editors.get(editorEl);
      let sel = this.getEditorSelectionOffsets(editorEl);
      if ((!sel || sel.start === sel.end) && entry?.savedSelection && entry.savedSelection.start !== entry.savedSelection.end) {
        const maxLen = this.getEditorPlainTextLength(editorEl);
        const s = Math.max(0, Math.min(entry.savedSelection.start, maxLen));
        const e = Math.max(0, Math.min(entry.savedSelection.end, maxLen));
        if (s < e) {
          sel = { start: s, end: e };
        }
      }
      if (!sel || sel.start === sel.end) {
        return { appliedToSelection: false };
      }

      const extracted = this.extractRunsFromEditor(editorEl, defaultStyle);
      const { start, end } = sel;

      // Split runs cleanly at [start, end]
      const pieces = [];
      let pos = 0;
      for (const run of extracted.runs) {
        const rLen = run.text.length;
        const rStart = pos;
        const rEnd = pos + rLen;

        if (rEnd <= start || rStart >= end) {
          pieces.push({ run, selected: false });
        } else {
          if (rStart < start) {
            pieces.push({ run: { ...run, text: run.text.slice(0, start - rStart) }, selected: false });
          }
          const selFrom = Math.max(0, start - rStart);
          const selTo = Math.min(rLen, end - rStart);
          pieces.push({ run: { ...run, text: run.text.slice(selFrom, selTo) }, selected: true });
          if (rEnd > end) {
            pieces.push({ run: { ...run, text: run.text.slice(end - rStart) }, selected: false });
          }
        }
        pos = rEnd;
      }

      const selectedPieces = pieces.filter(p => p.selected);
      const allFlag = (prop) => selectedPieces.length > 0 && selectedPieces.every(p => !!p.run[prop]);
      const toggleVal = command === 'bold' ? !allFlag('bold')
        : command === 'italic' ? !allFlag('italic')
        : command === 'underline' ? !allFlag('underline')
        : command === 'strikethrough' ? !allFlag('strikethrough')
        : false;

      for (const p of selectedPieces) {
        switch (command) {
          case 'bold': p.run.bold = toggleVal; break;
          case 'italic': p.run.italic = toggleVal; break;
          case 'underline': p.run.underline = toggleVal; break;
          case 'strikethrough': p.run.strikethrough = toggleVal; break;
          case 'textColor': p.run.textColorHex = value || defaultStyle.textColorHex; break;
          case 'highlight': p.run.highlightColorHex = value || null; break;
          case 'fontSize': p.run.fontSizePx = Math.max(8, Math.min(160, parseInt(value, 10) || defaultStyle.fontSizePx)); break;
          case 'fontFamily': p.run.fontFamily = value || 'Sans'; break;
        }
      }

      const merged = this.mergeRuns(pieces.map(p => p.run));
      this.renderRunsToEditor(editorEl, merged, defaultStyle);
      editorEl.focus();
      this.setEditorSelectionOffsets(editorEl, start, end);

      return {
        appliedToSelection: true,
        textContent: merged.map(r => r.text).join(''),
        runsJson: JSON.stringify(merged),
        runs: merged
      };
    }
  }
};

window.lavariInterop.colorSchemeQuery.addEventListener('change', () => {
  if (window.lavariInterop.appearanceMode === 'system') {
    window.lavariInterop.setAppearance('system', window.lavariInterop.appearanceColor);
  }
});
