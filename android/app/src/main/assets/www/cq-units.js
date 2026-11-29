// Container query units (cqw, cqh, cqi, cqb, cqmin, cqmax) for engines without them: Safari before 16, so the iOS app
// on iOS 15, and Android WebViews before Chromium 105. Those engines drop every declaration that uses the units, so
// text and icons keep fixed sizes instead of following the widget. This copies just those declarations into a <style>
// after each sheet, with each unit read from a custom property that the nearest query container sets from its size.
// @container rules are not evaluated: such an engine still drops them.
(function () {
  'use strict';
  if (!window.CSS || !CSS.supports || CSS.supports('width', '1cqw') || !window.ResizeObserver) return;

  const UNIT = /(-?\d*\.?\d+)cq(w|h|i|b|min|max)\b/g;
  const HAS_UNIT = /\dcq(w|h|i|b|min|max)\b/;
  const AXIS = { w: 'w', i: 'w', h: 'h', b: 'h', min: 'min', max: 'max' };
  // appearance.js multiplies the font sizes in the panel's sheets by the widget's font scale, except on these
  const UNSCALED = /^(?:html|body|:root)(?:[\s,{[]|$)/i;
  // outside every query container the units are relative to the viewport
  const ROOT = ':root{--pb-cqw:1vw;--pb-cqh:1vh;--pb-cqmin:1vmin;--pb-cqmax:1vmax}';

  /** `value` split at `sep` where it isn't inside parentheses. */
  function splitTop(value, sep) {
    const parts = [];
    let depth = 0, start = 0;
    for (let i = 0; i < value.length; i++) {
      const c = value[i];
      if (c === '(') depth++;
      else if (c === ')') depth--;
      else if (c === sep && !depth) { parts.push(value.slice(start, i)); start = i + 1; }
    }
    return parts.concat(value.slice(start));
  }

  function scaleFont(prop, value) {
    if (prop === 'font-size') return 'calc((' + value + ') * var(--widget-font-scale, 1))';
    if (prop !== 'font') return value;
    // in the shorthand the size is the part with the units, before any /line-height
    const parts = splitTop(value, ' ');
    const i = parts.findIndex((p) => p.includes('--pb-cq'));
    const sizeAndLine = splitTop(parts[i], '/');
    sizeAndLine[0] = 'calc((' + sizeAndLine[0] + ') * var(--widget-font-scale, 1))';
    parts[i] = sizeAndLine.join('/');
    return parts.join(' ');
  }

  /** A sheet's declarations that use the units, rewritten, and the query containers it declares. */
  function parse(css) {
    css = css.replace(/\/\*[\s\S]*?\*\//g, '');
    const containers = [];
    let pos = 0;

    function skip() {
      for (let depth = 1; depth && pos < css.length; pos++) {
        if (css[pos] === '{') depth++;
        else if (css[pos] === '}') depth--;
      }
    }

    function rule(selector, body, keepAll) {
      const decls = [];
      for (const decl of body.split(';')) {
        const colon = decl.indexOf(':');
        if (colon === -1) continue;
        const prop = decl.slice(0, colon).trim();
        let value = decl.slice(colon + 1).trim();
        if (prop === 'container-type' || prop === 'container') {
          const type = prop === 'container' ? value.split('/')[1] || '' : value;
          if (/size/.test(type)) containers.push({ selector, inline: /inline-size/.test(type) });
        }
        if (!HAS_UNIT.test(value)) {
          if (keepAll) decls.push(prop + ':' + value);
          continue;
        }
        value = value.replace(UNIT, (m, n, unit) => 'calc(' + n + ' * var(--pb-cq' + AXIS[unit] + '))');
        if (!UNSCALED.test(selector) && !value.includes('--widget-font-scale')) value = scaleFont(prop, value);
        decls.push(prop + ':' + value);
      }
      return decls.length ? selector + '{' + decls.join(';') + '}' : '';
    }

    // keepAll: inside `@supports (… 1cqh)`, which such an engine skipped whole
    function block(keepAll) {
      let out = '';
      while (pos < css.length) {
        const open = css.indexOf('{', pos), close = css.indexOf('}', pos);
        if (close !== -1 && (open === -1 || close < open)) { pos = close + 1; return out; }
        if (open === -1) { pos = css.length; return out; }
        const prelude = css.slice(pos, open).replace(/^[\s\S]*;/, '').trim();
        pos = open + 1;
        if (/^@media\b/i.test(prelude)) {
          const inner = block(keepAll);
          if (inner) out += prelude + '{' + inner + '}';
        } else if (/^@supports\b/i.test(prelude) && HAS_UNIT.test(prelude) && !/^@supports\s+not\b/i.test(prelude)) {
          out += block(true);
        } else if (prelude[0] === '@') {
          skip(); // @container, @keyframes, @font-face, and the fallbacks in `@supports not (… 1cqh)`
        } else {
          const end = css.indexOf('}', pos);
          out += rule(prelude, css.slice(pos, end), keepAll);
          pos = end + 1;
        }
      }
      return out;
    }

    return { rules: block(false), containers };
  }

  // A container's children and pseudo-elements take the units from its size, so its own declarations keep those of
  // the container above. Its size goes in --pb-cw0/--pb-ch0 or --pb-cw1/--pb-ch1 by the parity of its depth among
  // containers: a container right inside another must not hide the outer size it reads with its own.
  function insideRule(depth, inline) {
    const sel = '[data-pb-cq="' + depth + (inline ? 'i' : 's') + '"]';
    const w = 'var(--pb-cw' + depth + ')';
    // an inline-size container only answers for widths; heights still come from the container above
    const h = inline ? 'var(--pb-cqh)' : 'var(--pb-ch' + depth + ')';
    return sel + ' > *,' + sel + '::before,' + sel + '::after{--pb-cqw:' + w + ';' + (inline ? '' : '--pb-cqh:' + h + ';')
      + '--pb-cqmin:min(' + w + ',' + h + ');--pb-cqmax:max(' + w + ',' + h + ')}';
  }
  const INSIDE = insideRule(0, false) + insideRule(0, true) + insideRule(1, false) + insideRule(1, true);

  // style.css keeps fallbacks for engines without the units in `@supports not (height: 1cqh)`; with the units filled
  // in they would override the real sizes
  function dropFallbacks(sheet) {
    for (let i = sheet.cssRules.length - 1; i >= 0; i--) {
      const rule = sheet.cssRules[i];
      if (rule.type !== CSSRule.SUPPORTS_RULE) continue;
      const prelude = rule.cssText.slice(0, rule.cssText.indexOf('{'));
      if (/^@supports\s+not\b/i.test(prelude) && HAS_UNIT.test(prelude)) sheet.deleteRule(i);
    }
  }

  function watchContainers(containers) {
    const selector = containers.map((c) => c.selector).join(',');
    const above = (el) => el.parentElement && el.parentElement.closest(selector);
    const sizes = new Map();
    const watched = new WeakSet();
    let frame = 0;
    // Sizes are written on the next frame: writing inside the callback can resize what the observer watches and
    // raise "ResizeObserver loop completed with undelivered notifications".
    const observer = new ResizeObserver((entries) => {
      for (const entry of entries) sizes.set(entry.target, entry.contentRect);
      if (!frame) frame = requestAnimationFrame(() => {
        frame = 0;
        sizes.forEach((rect, el) => {
          const depth = (el.getAttribute('data-pb-cq') || '0')[0];
          el.style.setProperty('--pb-cw' + depth, rect.width / 100 + 'px');
          el.style.setProperty('--pb-ch' + depth, rect.height / 100 + 'px');
        });
        sizes.clear();
      });
    });
    const observe = (el) => {
      if (watched.has(el)) return;
      watched.add(el);
      let depth = 0, inline = false;
      for (let a = above(el); a; a = above(a)) depth++;
      for (const c of containers) if (el.matches(c.selector)) inline = c.inline; // the last match wins, as in the cascade
      el.setAttribute('data-pb-cq', (depth % 2) + (inline ? 'i' : 's'));
      // moved to the other parity: the old size would hide the outer one
      el.style.removeProperty('--pb-cw' + (1 - depth % 2));
      el.style.removeProperty('--pb-ch' + (1 - depth % 2));
      observer.observe(el);
    };
    const unobserve = (el) => { watched.delete(el); observer.unobserve(el); sizes.delete(el); };
    // no longer a container (a key that lost its icon size): its children take the units from the container above again
    const release = (el) => {
      unobserve(el);
      el.removeAttribute('data-pb-cq');
      for (const p of ['--pb-cw0', '--pb-ch0', '--pb-cw1', '--pb-ch1']) el.style.removeProperty(p);
    };
    const each = (node, fn) => {
      if (node.nodeType !== 1) return;
      if (node.matches(selector)) fn(node);
      node.querySelectorAll(selector).forEach(fn);
    };
    each(document.documentElement, observe);
    new MutationObserver((records) => {
      for (const r of records) {
        if (r.type === 'attributes') {
          if (r.target.matches(selector)) observe(r.target);
          else if (watched.has(r.target)) release(r.target);
          continue;
        }
        r.removedNodes.forEach((node) => each(node, unobserve));
        r.addedNodes.forEach((node) => each(node, observe));
      }
    }).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
  }

  async function start() {
    const links = Array.from(document.querySelectorAll('link[rel="stylesheet"]'));
    const sheets = await Promise.all(links.map((link) => fetch(link.href).then((r) => {
      if (!r.ok) throw new Error(r.status + ' ' + link.href);
      return r.text();
    })));
    const parsed = sheets.map(parse);
    const containers = parsed.flatMap((p) => p.containers);
    if (!containers.length) return;
    links.forEach((link, i) => {
      const text = (i === 0 ? ROOT + INSIDE : '') + parsed[i].rules;
      if (!text) return;
      const style = document.createElement('style');
      style.setAttribute('data-cq-units', '');
      style.textContent = text;
      link.after(style);
      if (link.sheet) dropFallbacks(link.sheet);
    });
    watchContainers(containers);
  }

  start().catch((e) => console.warn('[cq-units] container units not filled in:', e));
})();
