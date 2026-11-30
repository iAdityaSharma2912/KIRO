(() => {
  const byId = id => document.getElementById(id);
  const presets = {
    mint: {theme: 'graphite', accent: '#79cab9'},
    dusk: {theme: 'midnight', accent: '#a9b6ef'},
    sand: {theme: 'warm', accent: '#e5ba8a'}
  };
  const styles = ['scenery', 'clock', 'quiet'];
  const defaults = {completed:false, dashboardName:'Nivora', assistantName:'Nivora AI', homeStyle:'scenery', palette:'mint'};
  let profile;
  let openedOnLoad = false;

  function escaped(value) {
    const text = document.createElement('span');
    text.textContent = value;
    return text.innerHTML;
  }

  function homeWidget(pages) {
    return pages.find(page => page.id === 'home')?.widgets.find(widget => widget.id === 'animated-clock');
  }

  function homeMarkup(base, style) {
    if (style === 'scenery') return base;
    const css = style === 'clock'
      ? '.desk-pet{display:none}.clock{justify-self:center;text-align:center;margin-inline-start:0}'
      : '.desk-pet,canvas{display:none}.stage{background:#131719;mask-image:none}.stage::after{display:none}.clock{justify-self:center;text-align:center;margin-inline-start:0}';
    return base.replace('</style>', css + '\n</style>');
  }

  async function templates() {
    if (!profile) {
      const response = await fetch('/panel/nivora-profile.json');
      if (!response.ok) throw new Error('The dashboard layouts could not be loaded.');
      profile = await response.json();
    }
    return JSON.parse(JSON.stringify(profile));
  }

  async function apply(config, preferences, save) {
    const previous = JSON.parse(JSON.stringify(config));
    const fresh = !config.nivora?.completed;
    const template = await templates();
    if (fresh) {
      config.pages = template.pages;
      config.shortcuts = template.shortcuts;
      config.display = {...config.display, homePage:'home', pageBar:'hidden', artTint:false, appearance: {style:'flat',font:'sans'}};
    }
    const home = homeWidget(config.pages);
    if (home && (fresh || config.nivora.homeStyle !== preferences.homeStyle))
      home.options.html = homeMarkup(homeWidget(profile.pages).options.html, preferences.homeStyle);
    const assistant = config.pages.find(page => page.id === 'kiro-assistant');
    const widget = assistant?.widgets.find(item => item.id === 'kiro-chat');
    if (assistant && widget) {
      assistant.title = preferences.assistantName;
      const title = '<h1 data-nivora-title>' + escaped(preferences.assistantName) + '</h1>';
      widget.options.html = widget.options.html.replace(/<h1(?: data-nivora-title)?>[^<]*<\/h1>/, () => title);
    }
    Object.assign(config.display, presets[preferences.palette]);
    config.nivora = preferences;
    try {
      if (await save() === false) throw new Error('Could not save. Reload the dashboard if another window changed it.');
    } catch (error) {
      Object.assign(config, previous);
      throw error;
    }
  }

  window.NivoraSetup = {
    sync(config, save) {
      const prefs = {...defaults, ...config.nivora};
      byId('productName').textContent = prefs.dashboardName;
      document.title = prefs.dashboardName + ' · Settings';
      document.documentElement.dataset.nivoraPalette = prefs.palette;
      const dialog = byId('nivoraSetup');
      const form = byId('nivoraForm');
      function open() {
        if (dialog.open) return;
        form.elements.dashboardName.value = prefs.dashboardName;
        form.elements.assistantName.value = prefs.assistantName;
        form.elements.homeStyle.value = styles.includes(prefs.homeStyle) ? prefs.homeStyle : defaults.homeStyle;
        form.elements.palette.value = Object.hasOwn(presets,prefs.palette) ? prefs.palette : defaults.palette;
        byId('nivoraSetupError').textContent = '';
        dialog.showModal();
      }
      byId('personalize').onclick = open;
      byId('nivoraLater').onclick = () => dialog.close();
      form.onsubmit = async event => {
        event.preventDefault();
        const data = new FormData(form);
        const dashboardName = data.get('dashboardName').trim();
        const assistantName = data.get('assistantName').trim();
        const homeStyle = data.get('homeStyle');
        const palette = data.get('palette');
        if (!dashboardName || !assistantName || !styles.includes(homeStyle) || !Object.hasOwn(presets,palette)) {
          byId('nivoraSetupError').textContent = 'Enter both names and choose a Home style and palette.';
          return;
        }
        const button = byId('nivoraDone');
        button.disabled = true;
        try {
          await apply(config,{completed:true,dashboardName,assistantName,homeStyle,palette},save);
          dialog.close();
        } catch (error) {
          byId('nivoraSetupError').textContent = error.message;
        } finally {
          button.disabled = false;
        }
      };
      if (!prefs.completed && !openedOnLoad) {
        openedOnLoad = true;
        open();
      }
    }
  };
})();
