(() => {
  'use strict';
  if (window.__dualSubInstalled) return;
  window.__dualSubInstalled = true;
  const defaultMode = 'danish';
  const outputModes = {
    danish:{name:'Dansk',code:'DA',action:'Lav dansk spor',targets:'dansk'},
    english:{name:'Engelsk',code:'EN',action:'Find engelsk spor'},
    dual:{name:'Dansk',code:'DA',action:'Lav dual-sub',targets:'dansk eller vietnamesisk',dual:true},
    englishVietnamese:{name:'Engelsk',code:'EN',action:'Lav dual-sub',targets:'vietnamesisk',dual:true}
  };
  const mainLanguages = [
    {id:'da',name:'Dansk',abbreviation:'DA'},
    {id:'vi',name:'Vietnamesisk',abbreviation:'VI'},
    {id:'en',name:'Engelsk',abbreviation:'EN'}
  ];
  const lookupLabels = {
    ready:'Klar', online:'Fundet online', noMatch:'Intet match', pending:'Søger …',
    waiting:'Venter på Bazarr', setup:'Mangler Bazarr', mediaMissing:'Mangler i Bazarr',
    unavailable:'Bazarr utilgængelig', unchecked:'Ikke søgt'
  };
  const defaults = mode => ({size:60, dx:960, dy:outputModes[mode].dual?52:1028, vx:960, vy:1028, d:0, v:0, slot:1, background:'outline', danish:'white', vietnamese:'white'});
  const clamp = (x,min,max) => Math.max(min, Math.min(max,x));
  const canonical = v => Array.isArray(v) ? v.map(canonical) : v && typeof v === 'object'
    ? Object.fromEntries(Object.entries(v).map(([k,x]) => [k.charAt(0).toLowerCase()+k.slice(1),canonical(x)])) : v;
  let template, seriesTemplate, activePanel = null;
  const api = () => window.ApiClient;
  const isVideo = item => ['Movie','Episode'].includes(item?.Type);
  const inProgress = state => state==='queued' || state==='working';
  const videoPath = id => 'videos/' + id;
  const withMode = (path, mode) => mode==='dual' ? path : path+(path.includes('?')?'&':'?')+'mode='+mode;
  const makeLabel = mode => outputModes[mode].action;
  const openAiNotice = 'Titel og replikker sendes til OpenAI til oversættelse og korrektur. Begge dele afregnes efter forbrug.';
  const isOpenAi = id => id === 'openai' || id === 'openai-luna' || id === 'openai-sol';
  const approveTiming = (uncertainSource, source) => !!source && uncertainSource === source;
  const priceBasis = 'Pris pr. 100 replikker pr. nyt spor, inkl. korrektur.';
  const modelNames = new Map([['gpt-5.6-luna','GPT-5.6 Luna'],['gpt-6.2-sol','GPT-6.2 Sol']]);
  const dkkPerUsd = 6.8178; // Nationalbanken, 24 November 2026
  const currency = new Intl.NumberFormat('da-DK', {style:'currency',currency:'DKK'});
  function dkk(usd) {
    const amount = usd * dkkPerUsd;
    return amount > 0 && amount < 0.005 ? 'under ' + currency.format(0.01) : currency.format(amount);
  }
  function priceQuote(usd) {
    if (!Number.isFinite(usd)) return '';
    const quote = dkk(usd);
    return quote.startsWith('under ') ? quote : 'ca. ' + quote;
  }
  function updatePriceLabels(container, choices, full = false) {
    for (const node of container.querySelectorAll('[data-price]')) {
      const quote = priceQuote(choices.get(node.dataset.price)?.estimateUsdPer100Cues);
      node.textContent = quote ? (full ? 'Overslag ' + quote + ' / 100 replikker' : '· ' + quote) : '';
    }
  }
  function showJobPrice(node, {spend, estimatedUsd}) {
    const estimate = priceQuote(estimatedUsd);
    let text = estimate ? 'Overslag ' + estimate : '';
    if (spend?.reported > 0) {
      text = 'API-forbrug ' + priceQuote(spend.usd) + (spend.unreported ? ' · delvist opgjort' : '');
    } else if (spend?.unreported > 0) {
      text = 'API-forbrug kunne ikke opgøres';
    }
    node.hidden = !text;
    node.textContent = text;
    node.title = spend?.reported > 0
      ? 'Beregnet ud fra de rapporterede tokens (' + spend.usd.toFixed(6) + ' USD) med omtrentlig kurs til DKK.'
      : estimate ? 'Overslag for ny oversættelse og korrektur fra det valgte kildespor.' : '';
    return !!text;
  }
  function showJobModels(node, {models}) {
    const names = (models || []).filter(name => typeof name === 'string' && name.trim()).map(name =>
      modelNames.get(name) ?? name);
    const unknown = names.length !== (models?.length ?? 0);
    const text = names.length ? (names.length === 1 ? 'Model ' : 'Modeller ') + names.join(', ') +
      (unknown ? ' · Nogle dele mangler modelnavn' : '') : unknown ? 'Model ikke registreret' : '';
    if (node.textContent !== text) node.textContent = text;
    node.hidden = !text;
    return !!text;
  }
  function showSourceSuggestion(node, suggestion, select) {
    node.hidden = !suggestion || select.value === suggestion.id ||
      ![...select.options].some(option => option.value === suggestion.id);
    if (node.hidden) return;
    node.querySelector('strong').textContent = suggestion.label;
    node.querySelector('small').textContent = suggestion.reason;
    node.querySelector('button').onclick = () => {
      select.value = suggestion.id;
      select.dispatchEvent(new Event('change',{bubbles:true}));
      select.focus({preventScroll:true});
    };
  }
  const requiresRestart = (resume, source) => !!resume && (resume.restartRequired || resume.source !== source);
  const newSourceNote = 'Vælg Start forfra for at bruge det valgte kildespor.';
  async function request(path, options = {}, binary = false) {
    const headers = {Authorization:'MediaBrowser Token="'+api().accessToken()+'"'};
    if (options.body) headers['Content-Type'] = 'application/json';
    const r = await fetch(api().getUrl('DualSub/' + path), {...options, headers, cache:'no-store'});
    if (!r.ok) {
      const reason = await r.json().catch(() => ({}));
      throw Error(reason.error || reason.Error || (r.status === 403 ? 'Din Jellyfin-konto skal have adgang til at administrere undertekster.' : 'Serveren svarede med HTTP ' + r.status + '.'));
    }
    return binary ? r.blob() : canonical(await r.json());
  }

  function watchUsage(panel, signal) {
    const usage = panel.querySelector('.ds-usage');
    const total = usage.querySelector('.ds-usage-total');
    const month = usage.querySelector('.ds-usage-month');
    const note = usage.querySelector('.ds-usage-note');
    let pending = false;
    const amount = spend => spend.unreported && !spend.reported ? 'Ikke oplyst'
      : spend.reported ? priceQuote(spend.usd) : dkk(0);
    async function refresh() {
      if (pending || signal.aborted || document.hidden) return;
      pending = true;
      try {
        const view = await request('settings/usage', {signal});
        total.textContent = 'I alt ' + amount(view.total);
        const monthValue = document.createElement('strong');
        monthValue.textContent = amount(view.thisMonth);
        month.replaceChildren('Denne måned', monthValue);
        const period = view.since ? 'Målt siden ' + new Date(view.since).toLocaleDateString('da-DK') + '.'
          : 'Opgørelsen starter ved første API-kald.';
        note.textContent = [period, view.total.unreported ? 'Delvis opgørelse.' : '', 'Beløb i kr. er omtrentlige.',
          view.pendingSave ? 'Seneste beløb afventer lagring.' : ''].filter(Boolean).join(' ');
        month.hidden = false;
      } catch (error) {
        if (error.name !== 'AbortError') {
          total.textContent = 'Utilgængeligt';
          month.hidden = true;
          note.textContent = error.message;
        }
      } finally { pending = false; }
    }
    usage.hidden = false;
    usage.addEventListener('toggle', () => { if (usage.open) void refresh(); }, {signal});
    const timer = setInterval(refresh, 12_000);
    signal.addEventListener('abort', () => clearInterval(timer), {once:true});
    void refresh();
  }

  const providerStatusLabels = {
    ready:'Klar', setup:'Mangler opsætning', checking:'Tjekker …',
    unavailable:'Utilgængelig', missing:'Mangler model', denied:'Adgang afvist',
    busy:'Begrænset', unknown:'Kan ikke tjekkes'
  };
  const providerState = (statuses, id, configured) =>
    configured ? statuses.get(id) || 'checking' : 'setup';

  function showProviderStatus(node, state) {
    if (node.dataset.state === state) return;
    node.dataset.state = state;
    node.textContent = providerStatusLabels[state];
  }

  function lookupInProgress(lookup) {
    return lookup?.state==='pending' || lookup?.state==='waiting';
  }

  function languageStatus(item, id) {
    if (item.languages?.some(track => track.id === id)) return 'ready';
    if (item.lookup?.found?.includes(id)) return 'online';
    if (item.lookup?.searched?.includes(id)) return 'noMatch';
    const state = item.lookup?.state;
    return Object.hasOwn(lookupLabels,state) ? state : 'unchecked';
  }

  function showLanguageOverview(section, items, season = false) {
    const counts = new Map();
    for (const {id,label} of items.flatMap(item => item.languages || [])) {
      const count = (counts.get(id)?.count || 0) + 1;
      counts.set(id,{label,count});
    }
    const rows = mainLanguages.map(({id,name}) => {
      const states = items.map(item => languageStatus(item,id));
      return {id,name,state:states[0],ready:states.filter(s=>s==='ready').length,online:states.filter(s=>s==='online').length};
    });
    const searching = season && items.some(item => lookupInProgress(item.lookup));
    const key = JSON.stringify([items.length,[...counts],rows,searching]);
    if (section.dataset.languages === key) return;
    section.dataset.languages = key;
    const indicator = section.querySelector('.ds-lookup-indicator');
    if (indicator) indicator.hidden = !searching;
    const list = section.querySelector('.ds-language-list');
    list.replaceChildren(...rows.map(({id,name,state,ready,online}) => {
      const row = document.createElement('li');
      const status = document.createElement('b');
      status.dataset.state = season ? ready ? 'ready' : 'unchecked' : state;
      status.textContent = season ? ready+'/'+items.length : lookupLabels[state];
      row.append(name+' ',status);
      if (season && online > 0) {
        const found = document.createElement('b');
        found.dataset.state = 'online';
        found.textContent = '+'+online+' online';
        row.append(' ',found);
      }
      counts.delete(id);
      return row;
    }));
    const other = section.querySelector('.ds-other-languages');
    other.hidden = counts.size===0;
    other.querySelector('p').textContent = [...counts.values()].map(({label,count}) =>
      season ? label+' '+count+'/'+items.length : label).join(' · ');
  }

  function showEpisodeLanguages(container, episode) {
    const states = mainLanguages.map(({id}) => languageStatus(episode,id));
    const key = states.join(',');
    if (container.dataset.languages === key) return;
    container.dataset.languages = key;
    container.replaceChildren(...mainLanguages.map(({name,abbreviation}, index) => {
      const badge = document.createElement('span');
      badge.className = 'ds-episode-language';
      badge.dataset.state = states[index];
      badge.title = name+' · '+lookupLabels[states[index]];
      badge.setAttribute('role','img');
      badge.setAttribute('aria-label',badge.title);
      badge.textContent = abbreviation;
      return badge;
    }));
  }

  function updateProviderOptions(select, statuses, scope = '') {
    for (const option of select.options) {
      if (!option.value) continue;
      const state = providerState(statuses, option.value, !option.disabled);
      const text = providerLabels[option.value] + scope + ' · ' + providerStatusLabels[state];
      if (option.textContent !== text) option.textContent = text;
    }
  }

  function watchProviderStatus(signal, isVisible, update) {
    let pending = false, lastRequest = -Infinity;
    async function refresh() {
      const now = performance.now();
      if (signal.aborted || pending || document.hidden || !isVisible() || now - lastRequest < 12_000) return;
      pending = true;
      lastRequest = now;
      try {
        const statuses = await request('translation/status', {signal});
        if (!signal.aborted) update(new Map(statuses.map(p => [p.id, p.state])));
      } catch {
        if (!signal.aborted) update(new Map(Object.keys(providerLabels).map(id => [id, 'unknown'])));
      } finally {
        pending = false;
      }
    }
    const timer = setInterval(refresh, 16_000);
    document.addEventListener('visibilitychange', refresh, {signal});
    signal.addEventListener('abort', () => clearInterval(timer), {once:true});
    return refresh;
  }

  async function open(item, trigger, buttonStatus, initialMode, checkTiming = false, showUsage = false, seriesReview) {
    const parent = seriesReview?.panel ?? null;
    if (activePanel !== parent || (parent && !parent.open)) return;
    buttonStatus?.pause();
    const panel = document.createElement('dialog');
    activePanel = panel;
    function restoreParent() {
      activePanel = parent?.open ? parent : null;
      if (activePanel) void seriesReview.onReturn();
      else {
        buttonStatus?.refresh();
        if (trigger.isConnected) trigger.focus({preventScroll:true});
      }
    }
    const path = videoPath(item.Id);
    let mode = initialMode ?? buttonStatus?.modeFor(item.Id) ?? defaultMode, modeRevision = 0;
    const modeRequest = (url, options, binary) => request(withMode(url,mode),options,binary);
    const draftKey = () => 'ds-'+item.Id+(mode==='dual'?'':mode==='danish'?'-da':'-'+mode);
    let state, timer, renderTimer, life = new AbortController(), stillReq, clipReq;
    let stillUrl, clipUrl, hasPreview = false, playing = false, moving = false, submitting = false, revision = 0;
    let returnAfterSave = false;
    let model = defaults(mode);
    try {
      if (!template) {
        const r = await fetch(api().getUrl('DualSub/assets/panel.html'),{cache:'no-store'});
        if (!r.ok) throw Error('Panelet kunne ikke indlæses.');
        template = await r.text();
      }
      panel.className = 'ds-dialog'; panel.setAttribute('aria-labelledby','ds-title');
      panel.innerHTML = template;
      document.body.append(panel);
      if (showUsage) watchUsage(panel, life.signal);
      const el = q => panel.querySelector(q);
      const all = q => [...panel.querySelectorAll(q)];
      const show = (q,b) => { el(q).hidden = !b; };
      const write = (q,t) => { if(el(q).textContent !== t) el(q).textContent = t; };
      const fail = message => { write('.ds-error',message); show('.ds-error',!!message); };
      const draftLayout = () => ({
        size:model.size,
        placement:{dx:model.dx,dy:model.dy,vx:model.vx,vy:model.vy},
        appearance:{background:model.background,danish:model.danish,vietnamese:model.vietnamese}
      });
      const reviewing = () => state && (state.state === 'review' || state.state === 'style');
      const provider = () => el('.ds-providers input:checked:not(:disabled)')?.value;
      const sourcePicker = el('.ds-source-picker select');
      const timingSource = el('.ds-timing-source');
      const modePicker = el('.ds-output');
      const languages = el('.ds-language-overview');
      let languageTimer, loadingLanguages = false, checkingOnline = false;
      async function loadLanguages() {
        if (loadingLanguages || life.signal.aborted) return;
        clearTimeout(languageTimer);
        loadingLanguages = true;
        try {
          const availability = await request(path+'/language-availability',{signal:life.signal});
          if (life.signal.aborted) return;
          languages.querySelector('h3').textContent = 'Tilgængelige spor';
          showLanguageOverview(languages,[availability]);
          checkingOnline = lookupInProgress(availability.lookup);
          languages.hidden = reviewing();
        } catch {
          if (!life.signal.aborted && !languages.dataset.languages) {
            languages.querySelector('h3').textContent = 'Sproglisten kunne ikke hentes';
            languages.hidden = reviewing();
          }
        } finally {
          loadingLanguages = false;
          if (checkingOnline && !life.signal.aborted) languageTimer = setTimeout(loadLanguages,3500);
        }
      }
      life.signal.addEventListener('abort',()=>clearTimeout(languageTimer),{once:true});
      let providerStatuses = new Map();
      function displayProviderStatus() {
        for (const input of all('.ds-providers input')) {
          const status = input.closest('label').querySelector('.ds-provider-status');
          showProviderStatus(status, providerState(providerStatuses, input.value, !input.disabled));
        }
      }
      const refreshProviderStatus = watchProviderStatus(life.signal, () => panel.open && state?.state === 'translation', statuses => {
        providerStatuses = statuses;
        displayProviderStatus();
      });
      function updateProviderNote(){
        const chosen=provider();
        const notice = isOpenAi(chosen) ? (chosen==='openai' ? openAiNotice : priceBasis + ' ' + openAiNotice) :
          chosen ? '' : 'Åbn DualSub under Dashboard → Plugins for at tilslutte en tjeneste.';
        const sourceChange = state?.resume && !state.resume.restartRequired && requiresRestart(state.resume,sourcePicker.value);
        write('.ds-provider-note',[notice, sourceChange ? newSourceNote : ''].filter(Boolean).join(' '));
        showSourceSuggestion(el('.ds-source-suggestion'),state?.suggestedSource,sourcePicker);
        write('.ds-primary', approveTiming(state?.uncertainSource,sourcePicker.value) ? 'Oversæt alligevel'
          : state?.resume ? 'Fortsæt' : 'Oversæt');
        updateControls();
      }
      function displayProviders(next){
        const selectedSource = next.resume?.source || next.uncertainSource || sourcePicker.value;
        sourcePicker.replaceChildren(...(next.sources || []).map(s => new Option(s.label, s.id)));
        if ([...sourcePicker.options].some(o=>o.value===selectedSource)) sourcePicker.value=selectedSource;
        sourcePicker.disabled=sourcePicker.options.length<2;
        const choices=next.providers || [];
        const byId=new Map(choices.map(choice=>[choice.id,choice]));
        const configured=choices.filter(p=>p.configured).map(p=>p.id);
        const active=provider();
        const selected=[next.resume?.provider,active,next.preferred,...configured].find(id=>configured.includes(id));
        all('.ds-providers input').forEach(input=>{
          input.closest('label').hidden = !byId.has(input.value);
          input.disabled=!configured.includes(input.value);input.checked=input.value===selected;
        });
        updatePriceLabels(panel,byId,true);
        displayProviderStatus();
        updateProviderNote();
        void refreshProviderStatus();
      }
      function release(url) { if (url) URL.revokeObjectURL(url); }
      function remember() {
        if (!state) return;
        write('.ds-default-status','');
        try { sessionStorage.setItem(draftKey(),JSON.stringify({attempt:state.attempt,model})); } catch {}
      }
      function restore() {
        const layout=state.layout;
        model=layout ? {...defaults(mode), ...layout.placement, ...layout.appearance, size:layout.size} : defaults(mode);
        try {
          const last = JSON.parse(sessionStorage.getItem(draftKey()));
          if (last?.attempt === state.attempt) model = {...model,...last.model};
        } catch {}
      }
      function coord(lang) {
        const x = model[lang+'x'], y = model[lang+'y'];
        return {left:(x/19.2)+'%',top:(y/10.8)+'%', transform:'translate(-50%,'+(y <= 540 ? '0' : '-100%')+')'};
      }
      function updateControls() {
        el('.ds-range').value=model.size; el('.ds-size output').value=model.size;
        el('.ds-range').style.setProperty('--ds-fill',((model.size-28)/68*100)+'%');
        all('[data-slot]').forEach(b => {
          const i=Number(b.dataset.slot);b.setAttribute('aria-pressed',i===model.slot);
          if(state?.clips?.length){const t=Math.round(state.clips[i]);b.title='Scene ved '+Math.floor(t/60)+':'+String(t%60).padStart(2,'0');}
        });
        all('[data-delay]').forEach(input => { if(input !== document.activeElement) input.value=model[input.dataset.delay]; });
        all('[data-look]').forEach(b => b.setAttribute('aria-pressed',b.dataset.look===model.background));
        all('[data-color]').forEach(s => s.value=model[s.dataset.color]);
        all('.ds-grip').forEach(grip => Object.assign(grip.style,coord(grip.dataset.lang)));
        el('.ds-move').setAttribute('aria-pressed',moving);
        show('.ds-draghelp',moving); show('.ds-handles',moving && !playing);
        const translating = state?.state === 'translation';
        const cannotTranslate = submitting || !provider() || !sourcePicker.value;
        timingSource.disabled=submitting;
        el('.ds-test-timing').disabled=submitting;
        el('.ds-match-timing').disabled=submitting || !timingSource.value;
        el('.ds-restart-job').disabled = cannotTranslate;
        el('.ds-primary').disabled=submitting || reviewing() && !hasPreview ||
          translating && (cannotTranslate || requiresRestart(state.resume,sourcePicker.value));
      }
      const playLabel = el('.ds-play').textContent;
      function playbackMode(on) {
        playing=on;
        show('.ds-video',on);show('.ds-still',!on);
        write('.ds-play',on?'▧ Vis billede':playLabel);
        if (!on) { el('.ds-video').pause(); clipReq?.abort(); }
        show('.ds-handles',moving&&!on);
      }
      function reviewPath(kind) { return path+'/review/'+state.attempt+'/'+model.slot+'/'+kind; }
      function appearanceQuery() { return new URLSearchParams(Object.fromEntries(['size','dx','dy','vx','vy','background','danish','vietnamese','d','v'].map(k=>[k,model[k]]))); }
      function refreshStill(delay=0) {
        clearTimeout(renderTimer);stillReq?.abort();clipReq?.abort();revision++;
        hasPreview=false; playbackMode(false);updateControls();
        const rev=revision;
        write('.ds-frame-status','Opdaterer billede …');show('.ds-frame-status',true);
        const query = appearanceQuery();
        renderTimer=setTimeout(async () => {
          stillReq=new AbortController();
          try {
            const blob=await modeRequest(reviewPath('still')+'?'+query,{signal:stillReq.signal},true);
            if(rev!==revision || !panel.open) return;
            const url=URL.createObjectURL(blob), image=new Image(); image.src=url;
            try { await image.decode(); } catch(e) {release(url);throw e;}
            if(rev!==revision || !panel.open){release(url);return;}
            el('.ds-frame').style.setProperty('--ds-ratio',String(image.naturalWidth/image.naturalHeight));
            el('.ds-still').src=url;release(stillUrl);stillUrl=url;
            hasPreview=true;show('.ds-frame-status',false);fail('');updateControls();
          } catch(e){if(e.name!=='AbortError'&&rev===revision){write('.ds-frame-status','Billedet kunne ikke indlæses');fail(e.message+' Vælg en scene for at prøve igen.');}}
        },delay);
      }
      async function play(){
        if(playing){playbackMode(false);return;}
        clipReq?.abort();const req=new AbortController();clipReq=req;
        const oldSlot=model.slot;
        try{
          show('.ds-frame-status',true);write('.ds-frame-status','Henter klip …');
          const blob=await modeRequest(reviewPath('clip')+'?'+appearanceQuery(),{signal:req.signal},true);
          if(req.signal.aborted||oldSlot!==model.slot||!panel.open) return;
          release(clipUrl);clipUrl=URL.createObjectURL(blob);
          const v=el('.ds-video');v.src=clipUrl;playbackMode(true);show('.ds-frame-status',false);fail('');
          await v.play().catch(()=>{});
        }catch(e){if(e.name!=='AbortError'){show('.ds-frame-status',false);fail(e.message);}}
      }
      function showTimingSources(results = []) {
        const selected = timingSource.value;
        const sources = state.timingSources || [];
        const tested = new Map(results.map(result => [result.id,result]));
        timingSource.replaceChildren(...sources.map(source => {
          const result = tested.get(source.id);
          const suffix = result ? (result.reliable ? ' · Matcher talen' : ' · Usikker timing') : '';
          return new Option(source.label+suffix,source.id);
        }));
        if(sources.some(source=>source.id===selected)) timingSource.value=selected;
        show('.ds-reference-timing',sources.length>0);
      }

      function display(next, draft) {
        const previous=state;state=next;
        if(next.state!=='loading') buttonStatus?.show(item.Id,next,mode);
        const editing=reviewing(), busy=inProgress(next.state);
        const done=next.state==='ready' || next.state==='saved';
        if (returnAfterSave && done) { panel.close(); return; }
        const needsCheck=next.state==='unverified';
        const started=next.state!=='loading' && next.state!=='idle';
        const entered=editing && (!previous || previous.state!==next.state || previous.attempt!==next.attempt);
        panel.dataset.state=next.state;
        write('.ds-title',({loading:'Undertekster',idle:'Undertekster',queued:'Jobbet er i kø',working:'Arbejder med underteksterne',translation:next.resume?'Fortsæt oversættelse':'Oversæt undertekster',style:'Tilpas undertekster',review:'Tjek timing og udseende',ready:'Underteksterne er klar',saved:'Underteksterne er gemt',failed:'Arbejdet blev afbrudt',interrupted:'Oversættelsen er stoppet',canceled:'Jobbet er annulleret',missing:'Der mangler undertekster',unverified:'Timingen er usikker'})[next.state] || 'Undertekster');
        write('.ds-message',next.message);
        const estimate = describeRemaining(next.work);
        const hasPrice = showJobPrice(el('.ds-job-price'),next);
        const hasModels = showJobModels(el('.ds-job-model'),next);
        show('.ds-job-time',!!estimate || next.translationSeconds != null || hasPrice || hasModels);
        show('.ds-translation-eta',!!estimate);
        write('.ds-translation-eta',estimate);
        show('.ds-elapsed',next.translationSeconds != null);
        if (next.translationSeconds != null) write('.ds-elapsed b',formatDuration(next.translationSeconds));
        write('.ds-da-state',next.danish);write('.ds-vi-state',next.vietnamese);
        show('.ds-output',!editing);show('.ds-tracks',started);
        if (languages.dataset.languages) languages.hidden = editing;
        show('.ds-wait',busy);show('.ds-editor',editing);show('.ds-primary',!busy && next.state!=='loading');
        show('.ds-dismiss',!!parent || !done);
        show('.ds-cancel-job',!!next.canCancel);
        show('.ds-restart-job',next.state==='translation' && !!next.resume);
        show('.ds-edit',done && mode!=='english');
        show('.ds-find-other',needsCheck);
        show('.ds-providers',next.state==='translation');
        show('.ds-source-picker',next.state==='translation');
        if(next.state==='translation')displayProviders(next);
        else {
          show('.ds-source-suggestion',false);
          write('.ds-primary',editing?'Gem undertekster':done?'Færdig':needsCheck?'Se prøve':
            ['idle','canceled'].includes(next.state)?makeLabel(mode):next.state==='interrupted'?'Fortsæt':'Prøv igen');
        }
        updateControls();
        if(done){try{sessionStorage.removeItem(draftKey());}catch{}}
        if(done && inProgress(previous?.state)) void loadLanguages();
        if(entered){
          showTimingSources();
          write('.ds-match-status','');
          if(draft){model=draft;remember();}
          else restore();
          el('.ds-timing').open=next.state==='review';
          refreshStill();
        }
      }
      function poll() {
        clearTimeout(timer);
        if(!inProgress(state?.state) || !panel.open) return;
        const ticket=modeRevision;
        timer=setTimeout(async()=>{
          try{
            const next=await modeRequest(path,{signal:life.signal});
            if(ticket===modeRevision){display(next);if(!el('.ds-error').hidden)fail('');}
          }
          catch(e){if(e.name!=='AbortError'&&ticket===modeRevision)fail('Forbindelsen blev afbrudt. Panelet prøver igen.');}
          if(ticket===modeRevision)poll();
        },950);
      }
      async function start(retry, resume, replaceReview) {
        fail('');
        const query = new URLSearchParams({retry});
        if (resume) query.set('resume','true');
        if (replaceReview) query.set('replaceReview',replaceReview);
        const status=await modeRequest(path+'/start?'+query,{method:'POST',signal:life.signal});
        display(status);poll();
      }
      async function loadMode(check = false){
        const ticket=++modeRevision;
        clearTimeout(timer);
        panel.dataset.output=mode;
        const {name,code} = outputModes[mode];
        for (const node of all('[data-primary-code]')) node.textContent = code;
        for (const node of all('[data-primary-name]')) node.textContent = name;
        const grip = el('.ds-grip[data-lang=d]');
        const move = 'Flyt '+name.toLowerCase();
        grip.textContent = '✥ '+code;
        grip.title = move;
        grip.setAttribute('aria-label',move+'. Brug pilene eller træk.');
        moving=false;model=defaults(mode);
        fail('');
        display({state:'loading',message:'Henter status …',danish:'Venter',vietnamese:'Venter'});
        try {
          const next=await modeRequest(path,{signal:life.signal});
          if(ticket!==modeRevision || !panel.open) return;
          display(next.state==='idle' ? {...next,message:''} : next);poll();
          if (check && next.state==='unverified') await submitJob(false);
        } catch(e) {
          if(e.name!=='AbortError' && ticket===modeRevision){
            display({state:'idle',message:'',danish:'Venter',vietnamese:'Venter'});
            fail(e.message);
          }
        }
      }
      modePicker.querySelector('input[value="'+mode+'"]').checked=true;
      modePicker.onchange=e=>{
        mode=e.target.value;
        returnAfterSave=false;
        buttonStatus?.select(item.Id,mode);
        void loadMode();
      };
      write('.ds-movie',item.Name);
      void loadLanguages();
      if(item.BackdropImageTags?.length && api().getScaledImageUrl){
        const url=api().getScaledImageUrl(item.Id,{type:'Backdrop',index:0,maxWidth:800});
        el('.ds-art').style.backgroundImage='url('+JSON.stringify(url)+')';
      }
      async function openEditor() {
        display(await modeRequest(path+'/edit',{method:'POST',body:JSON.stringify({attempt:state.attempt}),signal:life.signal}));
      }
      async function submitJob(restart, findOther = false) {
        if (submitting) return;
        const other = el('.ds-find-other');
        submitting=true;modePicker.disabled=other.disabled=true;updateControls();fail('');
        try{
          if (state.state==='ready' || state.state==='saved') {
            if (state.state==='ready') await buttonStatus?.refreshSubtitles(item.Id,life.signal);
            panel.close();
          } else if(state.state==='translation'){
            const result=await modeRequest(path+'/translate',{method:'POST',body:JSON.stringify({
              attempt:state.attempt, provider:provider(), source:sourcePicker.value, restart,
              ...(approveTiming(state.uncertainSource,sourcePicker.value) && {acceptUncertainTiming:true})
            }),signal:life.signal});
            display(result);poll();
          }else if(reviewing()){
            const changes={attempt:state.attempt,danish:model.d,vietnamese:model.v,...draftLayout()};
            const next=await modeRequest(path+'/save',{method:'POST',body:JSON.stringify(changes),signal:life.signal});
            returnAfterSave=!!parent;
            display(next);
            playbackMode(false); poll();
          }else if (state.state==='unverified') {
            if (findOther) await start(true,false,state.attempt);
            else await openEditor();
          }else await start(state.state!=='idle',state.state==='interrupted');
        }catch(e){if(e.name!=='AbortError'){fail(e.message);updateControls();}}
        finally{submitting=false;modePicker.disabled=other.disabled=false;updateControls();}
      }
      el('.ds-primary').onclick=() => void submitJob(false);
      el('.ds-restart-job').onclick=() => void submitJob(true);
      el('.ds-find-other').onclick=() => void submitJob(false,true);
      el('.ds-cancel-job').onclick=async()=>{
        if (!state.canCancel) return;
        const button = el('.ds-cancel-job');
        button.disabled = modePicker.disabled = true;
        ++modeRevision;
        clearTimeout(timer);
        fail('');
        try {
          const body=JSON.stringify({attempt:state.attempt});
          display(await modeRequest(path+'/cancel',{method:'POST',body,signal:life.signal}));
        } catch(e) {
          if (e.name!=='AbortError') fail(e.message);
        } finally {
          button.disabled = modePicker.disabled = false;
          poll();
        }
      };
      el('.ds-edit').onclick=async()=>{
        const button=el('.ds-edit');
        button.disabled=true;modePicker.disabled=true;fail('');
        try{await openEditor();}
        catch(e){if(e.name!=='AbortError')fail(e.message);}
        finally{button.disabled=false;modePicker.disabled=false;}
      };
      async function timingAction(testing) {
        if(submitting || !reviewing() || !timingSource.value)return;
        submitting=true;modePicker.disabled=true;updateControls();fail('');
        const source = timingSource.value;
        const primaryOffset = model.d, vietnameseOffset = model.v;
        write('.ds-match-status',testing ? 'Tester spor mod talen …' : 'Matcher timing …');
        try {
          const action = testing ? 'test-timing' : 'reference-timing';
          const body = JSON.stringify({attempt:state.attempt,...(testing ? {primaryOffset,vietnameseOffset} : {source})});
          const next = await modeRequest(path+'/'+action,{method:'POST',body,signal:life.signal});
          if(testing){
            if(model.d!==primaryOffset || model.v!==vietnameseOffset){
              write('.ds-match-status','Test igen for den ændrede timing.');
              return;
            }
            showTimingSources(next.sources);
            const best=next.sources.find(entry=>entry.id===next.recommended);
            if(best){
              timingSource.value=best.id;
              const label=state.timingSources.find(entry=>entry.id===best.id).label;
              write('.ds-match-status',label+' anbefales. Matcher talen i '+best.matches+' af '+best.samples+' lydprøver.');
            } else write('.ds-match-status','Ingen sikre match i lydprøverne.');
          } else {
            const referenceOffset = source===outputModes[mode].code.toLowerCase() ? model.d :
              source==='vi' && outputModes[mode].dual ? model.v : 0;
            const draft={...model};
            for(const language of next.aligned) draft[language==='vi'?'v':'d']=referenceOffset;
            display(next,draft);
            write('.ds-match-status','Timingprøven er opdateret.');
          }
        } catch(e) {
          if(e.name!=='AbortError') write('.ds-match-status',e.message);
        } finally {
          submitting=false;modePicker.disabled=false;updateControls();
        }
      }
      el('.ds-test-timing').onclick=()=>void timingAction(true);
      el('.ds-match-timing').onclick=()=>void timingAction(false);
      el('.ds-save-default').onclick=async()=>{
        const button=el('.ds-save-default');
        const saved=JSON.stringify(draftLayout());
        button.disabled=true;
        write('.ds-default-status','Gemmer …');
        try {
          await modeRequest('layout/default',{method:'PUT',body:saved,signal:life.signal});
          write('.ds-default-status', JSON.stringify(draftLayout())===saved
            ? 'Gemt til nye film og afsnit' : 'Den forrige visning er gemt');
        } catch(e) {
          if(e.name!=='AbortError') write('.ds-default-status','Standarden kunne ikke gemmes. '+e.message);
        } finally {button.disabled=false;}
      };
      all('.ds-providers input').forEach(input=>input.addEventListener('change',updateProviderNote));
      sourcePicker.onchange=updateProviderNote;
      el('.ds-range').oninput=e=>{model.size=Number(e.target.value);remember();refreshStill(160);};
      el('.ds-swap').onclick=()=>{[model.dx,model.vx]=[model.vx,model.dx];[model.dy,model.vy]=[model.vy,model.dy];remember();refreshStill();};
      el('.ds-reset').onclick=()=>{
        model={...model,...defaults(mode),slot:model.slot};
        showTimingSources();
        if(!submitting)write('.ds-match-status','');
        remember();refreshStill();
      };
      el('.ds-move').onclick=()=>{moving=!moving;if(playing)playbackMode(false);updateControls();if(moving)el('.ds-grip').focus();};
      all('[data-slot]').forEach(b=>b.onclick=()=>{model.slot=Number(b.dataset.slot);remember();refreshStill();});
      all('[data-delay]').forEach(input=>input.onchange=()=>{
        const k=input.dataset.delay;
        model[k]=clamp(Number(input.value)||0,-30,30);input.value=model[k];
        showTimingSources();
        if(!submitting)write('.ds-match-status','');
        remember();refreshStill();
      });
      all('[data-look]').forEach(b=>b.onclick=()=>{model.background=b.dataset.look;remember();refreshStill();});
      all('[data-color]').forEach(s=>s.onchange=()=>{model[s.dataset.color]=s.value;remember();refreshStill();});
      el('.ds-play').onclick=play;
      all('.ds-grip').forEach(grip=>{
        const lang=grip.dataset.lang;
        let pointer=null,start;
        function move(x,y){model[lang+'x']=clamp(Math.round(x),96,1824);model[lang+'y']=clamp(Math.round(y),24,1056);updateControls();remember();}
        grip.onpointerdown=e=>{e.preventDefault();pointer=e.pointerId;grip.setPointerCapture(pointer);start={x:e.clientX,y:e.clientY,ax:model[lang+'x'],ay:model[lang+'y']};};
        grip.onpointermove=e=>{if(pointer!==e.pointerId)return;const rect=el('.ds-frame').getBoundingClientRect();hasPreview=false;
          move(start.ax+(e.clientX-start.x)*1920/rect.width,start.ay+(e.clientY-start.y)*1080/rect.height);};
        grip.onpointerup=grip.onpointercancel=e=>{if(pointer!==e.pointerId)return;pointer=null;refreshStill();};
        grip.onkeydown=e=>{const delta={ArrowUp:[0,-8],ArrowDown:[0,8],ArrowLeft:[-8,0],ArrowRight:[8,0]}[e.key];
          if(!delta)return;e.preventDefault();const step=e.shiftKey?4:1;move(model[lang+'x']+delta[0]*step,model[lang+'y']+delta[1]*step);refreshStill(110);};
      });
      panel.addEventListener('close',()=>{life.abort();stillReq?.abort();clipReq?.abort();clearTimeout(timer);clearTimeout(renderTimer);
        el('.ds-video').pause();release(stillUrl);release(clipUrl);panel.remove();restoreParent();},{once:true});
      el('.ds-close').onclick=el('.ds-dismiss').onclick=()=>panel.close();
      if (parent) write('.ds-dismiss','Tilbage til afsnit');
      panel.showModal(); el('.ds-close').focus();
      await loadMode(checkTiming);
    } catch(e){
      if(e.name==='AbortError')return;
      if(panel.open){
        const alert=panel.querySelector('.ds-error');alert.textContent=e.message;alert.hidden=false;
        panel.querySelector('.ds-wait').hidden=true;panel.querySelector('.ds-title').textContent='Kunne ikke åbne Dual-sub';
      }else{panel.remove();restoreParent();if(window.Dashboard?.alert)window.Dashboard.alert(e.message);}
    }
  }

  const episodeStates = {
    queued:'I kø', working:'Arbejder', ready:'Klar', saved:'Gemt',
    translation:'Vælg oversættelse', canceled:'Annulleret', unverified:'Tjek timing', missing:'Mangler undertekster', failed:'Prøv igen'
  };
  const providerLabels = {pc:'Computer',server:'Ollama-server','openai-luna':'GPT-5.6 Luna','openai-sol':'GPT-6.2 Sol',openai:'OpenAI API'};
  function formatDuration(seconds) {
    const minutes = Math.floor(seconds / 60);
    const ending = String(seconds % 60).padStart(2,'0');
    if (minutes < 60) return minutes + ':' + ending;
    return Math.floor(minutes / 60) + ':' + String(minutes % 60).padStart(2,'0') + ':' + ending;
  }
  function describeRemaining(work) {
    if (!work?.isTranslation) return '';
    if (work.remainingSeconds == null) return 'Beregner resterende tid …';
    if (work.remainingSeconds < 60) return 'Under 1 min. tilbage';
    const minutes = Math.ceil(work.remainingSeconds/60);
    const time = minutes < 60 ? minutes + ' min.' : Math.floor(minutes/60) + ' t. ' + minutes%60 + ' min.';
    return 'Ca. ' + time + ' tilbage';
  }

  async function openSeries(series, trigger, showUsage) {
    if (activePanel) return;
    const panel = document.createElement('dialog');
    activePanel = panel;
    const life = new AbortController();
    let timer;
    try {
      if (!seriesTemplate) {
        const response = await fetch(api().getUrl('DualSub/assets/series.html'),{cache:'no-store'});
        if (!response.ok) throw Error('Afsnitslisten kunne ikke indlæses.');
        seriesTemplate = await response.text();
      }
      panel.className = 'ds-dialog ds-series-dialog';
      panel.setAttribute('aria-labelledby','ds-series-title');
      panel.innerHTML = seriesTemplate;
      document.body.append(panel);
      if (showUsage) watchUsage(panel, life.signal);

      const el = selector => panel.querySelector(selector);
      const write = (node, text) => { if (node.textContent !== text) node.textContent = text; };
      const scroller = el('.ds-shell');
      const season = el('.ds-season'), selectAll = el('.ds-season-all');
      const list = el('.ds-episode-list'), submit = el('.ds-enqueue');
      const selection = el('.ds-selection'), batchTiming = el('.ds-batch-timing');
      const approve = el('.ds-save-reviewed'), confirmApproval = el('.ds-series-confirm');
      const confirmTitle = el('#ds-series-confirm-title'), confirmBack = el('.ds-confirm-back');
      const seriesBody = el('.ds-series-body');
      const languages = el('.ds-language-overview');
      const seriesTranslation = el('.ds-series-translation');
      const provider = el('.ds-series-provider');
      const timingPanel = el('.ds-series-timing');
      const timingReference = el('.ds-series-reference');
      const services = el('.ds-series-service-status');
      const modePicker = el('.ds-output');
      const note = el('.ds-series-note');
      const path = 'series/' + series.Id;
      const chosen = new Set(), choices = new Map(), timingFollowUp = new Set();
      const trackedByMode = Object.fromEntries(Object.keys(outputModes).map(key => [key,new Set()]));
      const status = new Map(), elements = new Map();
      let entries = [], loading = true, sending = false, revision = 0, mode = defaultMode;
      let expanded, pendingResume, pendingApproval, providerStatuses = new Map();
      const refreshProviderStatus = watchProviderStatus(life.signal,
        () => panel.open && (seriesTranslation.open || expanded && !expanded.fields.hidden), statuses => {
          providerStatuses = statuses;
          updateSeriesServiceStatus();
          if (expanded && !expanded.fields.hidden) updateInlineProvider(expanded);
        });
      const seasonKey = e => String(e.season ?? 'other');
      const current = () => entries.filter(e => seasonKey(e)===season.value);
      const commonReference = () => mode==='english' ? '' : timingReference.value;
      const canRetranslate = id => status.get(id)?.progress.canRetranslate === true;
      const needsTiming = id => mode!=='english' && status.get(id)?.progress.state==='unverified';
      const selectedReviews = () => [...chosen].filter(needsTiming).map(id => ({
        id, attempt:status.get(id).progress.attempt
      })).filter(review => review.attempt);
      const canSelect = ({progress}) => progress.canRetranslate ||
        ['idle','missing','failed','translation','interrupted','canceled'].includes(progress.state) ||
        (mode!=='english' && progress.state==='unverified');
      const canSelectSeason = e => canSelect(e) && !canRetranslate(e.id);
      function savedChoice({id,progress}) {
        const resume = progress.resume;
        if (mode==='english' || choices.has(id) || !resume?.provider || !resume?.source ||
            resume.restartRequired || progress.uncertainSource) return null;
        return ['translation','interrupted'].includes(progress.state) ? resume : null;
      }
      function needsChoice(episode) {
        if (savedChoice(episode)) return false;
        const {id,progress} = episode;
        return progress.state === 'translation'
          ? !choices.has(id) && (!provider.value || progress.resume?.restartRequired || progress.uncertainSource)
          : progress.state === 'interrupted' && !provider.value;
      }
      function timingChoices() {
        const eligible = [];
        for (const id of chosen) {
          const episode = status.get(id);
          const {state,attempt,uncertainSource:source,resume,preferred} = episode.progress;
          if (state !== 'translation' || !attempt || !source || choices.has(id) || requiresRestart(resume,source)) continue;
          const service = provider.value || preferred;
          if (![...provider.options].some(option => option.value && option.value === service && !option.disabled)) continue;
          const sourceLabel = episode.languages?.find(language => language.id === source)?.label || '';
          eligible.push({id,order:{attempt,provider:service,source,sourceLabel,restart:false,
            acceptUncertainTiming:true,batchTiming:true}});
        }
        return eligible;
      }
      function episodeChoiceLabel(id, progress) {
        if (choices.has(id)) return 'Redigér valg';
        if (progress.uncertainSource) return 'Tjek kildespor';
        if (provider.value && !progress.resume?.restartRequired) return 'Indstillinger';
        return progress.resume || progress.state === 'interrupted' ? 'Fortsæt' : 'Vælg oversættelse';
      }
      const showError = message => {
        write(el('.ds-series-error .ds-error'),message);
        el('.ds-series-error').hidden = !message;
      };

      function showSeriesReference(visible) {
        timingPanel.hidden = mode==='english' || !visible.length;
        if(timingPanel.hidden) return;
        const available = new Map(mainLanguages.map(language=>[language.id,language.name]));
        for(const entry of entries)
          for(const language of entry.languages || []) available.set(language.id,language.label);
        const options = [['','Automatisk'],...available];
        const selected = timingReference.value;
        if(options.length!==timingReference.options.length ||
           options.some(([id,label],i)=>timingReference.options[i]?.value!==id || timingReference.options[i]?.text!==label)){
          timingReference.replaceChildren(...options.map(([id,label])=>new Option(label,id)));
          if(available.has(selected)) timingReference.value=selected;
        }
        timingReference.disabled = sending;
        const reference = commonReference();
        write(el('.ds-series-reference-label'),available.get(reference) || 'Automatisk');
        const hint=el('.ds-series-reference-note');
        hint.hidden=!reference;
        if(reference){
          const batch=chosen.size ? [...chosen].map(id=>status.get(id)).filter(Boolean) : visible;
          const count=batch.filter(entry=>entry.languages?.some(language=>language.id===reference)).length;
          write(hint,`Sporet findes i ${count} af ${batch.length} ${chosen.size ? 'valgte afsnit' : 'afsnit i sæsonen'}. Timingen testes pr. afsnit.`);
        }
      }

      function summary() {
        const jobs = entries.filter(e => e.progress.state !== 'canceled' && trackedByMode[mode].has(e.id));
        const block = el('.ds-queue-summary'), progress = el('.ds-queue-progress');
        block.hidden = !jobs.length;
        if (!jobs.length) return;
        const count = (...states) => jobs.filter(e => states.includes(e.progress.state)).length;
        const ready = count('ready','saved'), pending = count('queued','working');
        const attention = jobs.length - ready - pending;
        block.hidden = (expanded != null || chosen.size > 0) && !pending;
        block.dataset.running = String(pending > 0);
        write(el('.ds-queue-count'), ready + ' af ' + jobs.length + ' klar');
        const details = [];
        if (pending) details.push(pending + ' i kø eller under behandling');
        if (attention) details.push(attention + ' kræver handling');
        write(el('.ds-queue-detail'), details.join(' · ') || 'Alle valgte afsnit er klar');
        progress.hidden = !ready && !pending;
        progress.max = jobs.length;
        progress.value = ready;
      }

      function collapseTranslation() {
        if (!expanded) return;
        expanded.form.hidden = true;
        expanded.action.setAttribute('aria-expanded','false');
        const id = expanded.input.value;
        if (status.has(id)) write(expanded.action,episodeChoiceLabel(id,status.get(id).progress));
        expanded = null;
        summary();
      }

      function inlineError(row, message) {
        write(row.error,message);
        row.error.hidden = !message;
      }

      function updateInlineProvider(row) {
        updateProviderOptions(row.provider, providerStatuses);
        const selected = [...row.provider.options].find(o => o.value === (provider.value || row.provider.value));
        const missingProvider = !selected || selected.disabled;
        const needsRestart = requiresRestart(row.resume,row.source.value) && !row.restart.checked;
        const needsTiming = approveTiming(row.uncertainSource,row.source.value);
        showSourceSuggestion(row.suggestion,row.suggestedSource,row.source);
        row.provider.closest('label').hidden = !!provider.value;
        row.providerStatus.hidden = !selected || !!provider.value;
        if (selected) showProviderStatus(row.providerStatus, providerState(providerStatuses, selected.value, !selected.disabled));
        row.submit.disabled = sending || !row.source.value || missingProvider || needsRestart;
        write(row.submit,needsTiming ? 'Brug sporet alligevel' : 'Gem valg');
        row.restart.closest('label').hidden = !row.resume;
        const quote = priceQuote(row.providerChoices.get(selected?.value)?.estimateUsdPer100Cues);
        const text = missingProvider
          ? 'Tilslut en tjeneste under Dashboard → Plugins → DualSub.'
          : isOpenAi(selected.value) ? [quote && 'Overslag ' + quote + ' pr. 100 replikker pr. nyt spor, inkl. korrektur.',openAiNotice].filter(Boolean).join(' ') : '';
        const message = [needsTiming ? 'Kildesporets timing er usikker.' : '',text,needsRestart ? newSourceNote : ''].filter(Boolean).join(' ');
        write(row.note,message);
        row.note.hidden = !message;
      }

      function saveEpisodeChoice(row, confirmed = false) {
        if (row.fields.hidden || row.submit.disabled) return false;
        const service = provider.value || row.provider.value;
        const acceptTiming = approveTiming(row.uncertainSource,row.source.value);
        if (acceptTiming && !confirmed) return false;
        choices.set(row.input.value, {
          attempt:row.attempt, provider:service, source:row.source.value,
          sourceLabel:row.source.selectedOptions[0].textContent, restart:row.restart.checked,
          ...(acceptTiming && {acceptUncertainTiming:true})
        });
        return true;
      }

      async function toggleTranslation(id) {
        const row = elements.get(id);
        if (expanded === row) { collapseTranslation(); return; }
        collapseTranslation();
        const ticket = Symbol();
        row.ticket = ticket;
        expanded = row;
        seriesTranslation.open = false;
        row.form.hidden = false;
        row.fields.hidden = row.suggestion.hidden = row.submit.hidden = row.restart.closest('label').hidden = true;
        row.action.setAttribute('aria-expanded','true');
        write(row.action,'Skjul valg');
        write(row.note,'Henter kildespor …');
        row.note.hidden = false;
        inlineError(row,'');
        summary();
        row.row.scrollIntoView({block:'nearest'});
        try {
          const view = await request(withMode(videoPath(id),mode),{signal:life.signal});
          if (expanded !== row || row.ticket !== ticket || life.signal.aborted) return;
          if (view.state !== 'translation') {
            status.get(id).progress = view;
            render();watch();
            return;
          }
          row.attempt = view.attempt;
          row.resume = view.resume;
          row.uncertainSource = view.uncertainSource;
          row.suggestedSource = view.suggestedSource;
          const saved = choices.get(id);
          row.source.replaceChildren(...(view.sources || []).map(s => new Option(s.label,s.id)));
          const preferredSource = saved?.source || row.resume?.source || row.uncertainSource;
          if (view.sources?.some(s => s.id === preferredSource)) row.source.value = preferredSource;
          row.source.disabled = row.source.options.length < 2;
          row.providerChoices = new Map((view.providers || []).map(p => [p.id,p]));
          row.provider.replaceChildren(...[...row.providerChoices.values()].map(choice => {
            const option = new Option(providerLabels[choice.id],choice.id);
            option.disabled = !choice.configured;
            return option;
          }));
          row.provider.value = [saved?.provider,row.resume?.provider,provider.value,view.preferred,...row.providerChoices.keys()]
            .find(key => row.providerChoices.get(key)?.configured) || '';
          row.restart.checked = saved?.restart === true;
          row.fields.hidden = row.submit.hidden = false;
          updateInlineProvider(row);
          void refreshProviderStatus();
          row.row.scrollIntoView({block:'nearest'});
        } catch(e) {
          if (expanded !== row || row.ticket !== ticket || e.name === 'AbortError') return;
          row.note.hidden = true;
          inlineError(row,e.message);
        }
      }

      async function cancelEpisode(id, attempt) {
        if (sending) return;
        sending = true;
        revision++;
        clearTimeout(timer);
        showError('');
        render();
        try {
          const view = await request(withMode(videoPath(id)+'/cancel',mode),{
            method:'POST',body:JSON.stringify({attempt}),signal:life.signal
          });
          if (life.signal.aborted) return;
          status.get(id).progress = view;
          trackedByMode[mode].add(id);
          chosen.delete(id);
        } catch(e) {
          if (!life.signal.aborted) showError(e.message);
        } finally {
          sending = false;
          if (!life.signal.aborted) { render();watch(); }
        }
      }

      function render() {
        const seasons = [...new Set(entries.map(seasonKey))];
        if (!loading && [...season.options].map(o=>o.value).join('|') !== seasons.join('|')) {
          const previous = season.value;
          season.replaceChildren(...seasons.map(key => new Option(
            key==='0' ? 'Specialafsnit' : key==='other' ? 'Afsnit uden sæsonnummer' : 'Sæson ' + key, key)));
          if (seasons.includes(previous)) season.value = previous;
        }
        el('.ds-season-tools').hidden = !entries.length;
        note.hidden = entries.length>0;
        if (!entries.length) write(note, loading ? 'Henter afsnit …' : 'Der er ingen videofiler til denne serie i biblioteket.');

        const visible = current();
        languages.hidden = !visible.length;
        if (visible.length) showLanguageOverview(languages,visible,true);
        if ([...elements.keys()].join('|') !== visible.map(e=>e.id).join('|')) {
          collapseTranslation();
          list.replaceChildren();
          elements.clear();
          for (const e of visible) {
            const row = el('.ds-episode-template').content.firstElementChild.cloneNode(true);
            const find = q => row.querySelector(q);
            const input = find('.ds-episode-check');
            input.value = e.id;
            input.setAttribute('aria-label',e.name);
            find('strong').textContent = e.name;
            const number = find('small');
            number.textContent = 'Afsnit ' + e.number + (e.endNumber>e.number ? '–' + e.endNumber : '');
            number.hidden = e.number == null || number.textContent === e.name;
            const link = find('.ds-episode-link');
            link.onclick = () => {
              void open({Id:e.id,Name:e.name},link,null,mode,true,showUsage,{
                panel,
                onReturn: async () => {
                  const previous = elements.get(e.id)?.link;
                  const focus = previous && !previous.hidden ? previous : scroller;
                  focus.focus({preventScroll:true});
                  await refresh();
                  if (activePanel !== panel || ![focus,document.body].includes(document.activeElement)) return;
                  const row = elements.get(e.id);
                  const target = row && (!row.link.hidden ? row.link : !row.input.disabled && row.input);
                  (target || scroller).focus({preventScroll:true});
                }
              });
            };
            const entry = {
              row, input, link, badge:find('.ds-episode-state'), action:find('.ds-episode-action'),
              languages:find('.ds-episode-languages'),
              work:find('.ds-episode-work'), message:find('.ds-episode-message'), time:find('.ds-episode-time'),
              price:find('.ds-job-price'), models:find('.ds-job-model'),
              duration:find('.ds-episode-time b'), estimate:find('.ds-translation-eta'), meter:find('.ds-episode-meter'), bar:find('.ds-episode-progress'),
              form:find('.ds-episode-translation'), fields:find('.ds-episode-fields'), note:find('.ds-episode-note'),
              error:find('.ds-episode-error'), source:find('.ds-episode-source'), provider:find('.ds-episode-provider'),
              suggestion:find('.ds-source-suggestion'),
              providerStatus:find('.ds-episode-provider-status'),
              submit:find('.ds-episode-submit'), restart:find('.ds-episode-restart')
            };
            entry.form.id = 'ds-translate-' + e.id;
            entry.bar.setAttribute('aria-label','Fremdrift · ' + e.name);
            entry.action.onclick = () => {
              const result = status.get(e.id).progress;
              if (result.canCancel) void cancelEpisode(e.id,result.attempt);
              else if (result.state === 'interrupted') void queueEpisodes([e.id],null,e.id);
              else void toggleTranslation(e.id);
            };
            entry.provider.onchange = entry.source.onchange = entry.restart.onchange = () => updateInlineProvider(entry);
            entry.form.onsubmit = event => {
              event.preventDefault();
              if (expanded !== entry || !saveEpisodeChoice(entry,true)) return;
              chosen.add(e.id);
              collapseTranslation();
              render();
              entry.action.focus({preventScroll:true});
            };
            elements.set(e.id,entry);
            list.append(row);
          }
        }
        for (const id of chosen) if (!status.has(id) || !canSelect(status.get(id))) chosen.delete(id);
        for (const id of timingFollowUp) {
          const episode = status.get(id);
          if (inProgress(episode?.progress.state)) continue;
          timingFollowUp.delete(id);
          if (needsTiming(id) && seasonKey(episode)===season.value) chosen.add(id);
        }
        showSeriesReference(visible);
        for (const [id,choice] of choices) {
          const progress = status.get(id)?.progress;
          if (progress?.state !== 'translation' || progress.attempt && progress.attempt !== choice.attempt ||
              choice.batchTiming && (!chosen.has(id) || progress.uncertainSource !== choice.source)) choices.delete(id);
        }
        for (const e of visible) {
          const entry = elements.get(e.id);
          const {row,input,link,badge,action,meter,bar,time} = entry;
          const {state,message,work,translationSeconds,canCancel,unreviewedCues,suggestedSource} = e.progress;
          const needsTranslation = state==='translation';
          const interrupted = state==='interrupted';
          const needsReview = state==='unverified';
          const working = inProgress(state);
          const done = state==='ready' || state==='saved';
          const retranslate = canRetranslate(e.id);
          const showMeter = working || done && trackedByMode[mode].has(e.id);
          const choice = choices.get(e.id);
          const preference = choice && [providerLabels[provider.value || choice.provider],choice.sourceLabel,
            choice.acceptUncertainTiming && 'Timing godkendt',choice.restart && 'Start forfra']
            .filter(Boolean).join(' · ');
          const common = (needsTranslation || interrupted) && chosen.has(e.id) && provider.value && !needsChoice(e)
            ? 'Bruger ' + providerLabels[provider.value] + ' ved start' : '';
          const showMessage = working || needsTranslation || interrupted ||
            (done && unreviewedCues > 0) || ['unverified','missing','failed'].includes(state);
          const suggestion = suggestedSource && expanded !== entry ? 'Prøv ' + suggestedSource.label.toLowerCase() + '.' : '';
          const referenceResult = done && e.progress.timingReference ? 'Timing matchet til ' + e.progress.timingReference.toLocaleLowerCase('da-DK') + '.' : '';
          const details = retranslate && chosen.has(e.id) ? 'Ny oversættelse ved start'
            : preference || common || [showMessage && message, showMessage && suggestion, referenceResult].filter(Boolean).join(' ');
          const remaining = describeRemaining(work);
          if (!needsTranslation && expanded===entry) collapseTranslation();
          showEpisodeLanguages(entry.languages,e);
          row.dataset.state = state;
          input.checked = chosen.has(e.id);
          input.disabled = sending || !canSelect(e);
          input.setAttribute('aria-label',retranslate ? 'Oversæt ' + e.name + ' igen' : e.name);
          badge.hidden = canCancel || needsTranslation || interrupted || needsReview || state==='idle';
          write(badge,episodeStates[state] || '');
          badge.title = message || '';
          action.hidden = !canCancel && !needsTranslation && !interrupted;
          entry.resume = e.progress.resume;
          write(action,canCancel ? 'Annullér' : expanded===entry ? 'Skjul valg' : episodeChoiceLabel(e.id,e.progress));
          if (canCancel) action.setAttribute('aria-label','Annullér ' + e.name);
          else action.removeAttribute('aria-label');
          if (needsTranslation) {
            action.setAttribute('aria-controls',entry.form.id);
            action.setAttribute('aria-expanded',String(expanded===entry));
          } else {
            action.removeAttribute('aria-controls');
            action.removeAttribute('aria-expanded');
          }
          action.disabled = sending;
          link.hidden = !needsReview;
          if (needsReview) {
            write(link,episodeStates.unverified);
            link.setAttribute('aria-label',episodeStates.unverified + ' · ' + e.name);
          }
          const hasPrice = showJobPrice(entry.price,e.progress);
          const hasModels = showJobModels(entry.models,e.progress);
          entry.work.hidden = !details && translationSeconds == null && !showMeter && !hasPrice && !hasModels;
          write(entry.message,details || '');
          time.hidden = translationSeconds == null;
          if (!time.hidden) write(entry.duration,formatDuration(translationSeconds));
          entry.estimate.hidden = !remaining;
          write(entry.estimate,remaining);
          meter.hidden = !showMeter;
          meter.dataset.done = String(done);
          if (done) { bar.max=1;bar.value=1; }
          else if (work) { bar.max=work.total;bar.value=work.completed; }
          else {
            bar.removeAttribute('value');bar.removeAttribute('max');
          }
        }
        const selectable = visible.filter(canSelectSeason);
        const allSelected = selectable.length>0 && selectable.every(e=>chosen.has(e.id));
        write(selectAll, allSelected ? 'Fjern sæsonvalg' : 'Vælg hele sæsonen');
        selectAll.disabled = sending || !selectable.length;
        const missing = [...chosen].filter(id => needsChoice(status.get(id))).length;
        submit.disabled = sending || !chosen.size || missing > 0;
        provider.disabled = sending;
        modePicker.disabled = sending;
        const timingOnly = chosen.size>0 && [...chosen].every(needsTiming);
        const resumeOnly = chosen.size>0 && [...chosen].every(id=>savedChoice(status.get(id)));
        write(submit, timingOnly ? 'Tjek timing for valgte' :
          resumeOnly ? 'Fortsæt valgte' : chosen.size>0 && [...chosen].every(canRetranslate) ? 'Oversæt igen' : makeLabel(mode));
        selection.dataset.needsChoice = String(missing > 0);
        const count = chosen.size===0 ? 'Ingen afsnit valgt'
          : chosen.size===1 ? '1 afsnit valgt' : chosen.size + ' afsnit valgt';
        const approved = [...chosen].filter(id => choices.get(id)?.acceptUncertainTiming).length;
        write(selection,[count,approved && 'Timing godkendt for ' + approved,missing && missing + ' mangler valg'].filter(Boolean).join(' · '));
        const pendingTiming = timingChoices().length;
        batchTiming.hidden = pendingTiming === 0;
        batchTiming.disabled = sending;
        write(batchTiming, 'Godkend timing (' + pendingTiming + ')');
        const reviews = selectedReviews();
        approve.hidden = !reviews.length;
        approve.disabled = sending;
        write(approve, 'Godkend og gem (' + reviews.length + ')');
        summary();
        if (expanded && !expanded.fields.hidden) updateInlineProvider(expanded);
        if (pendingResume && !inProgress(status.get(pendingResume)?.progress.state)) {
          const id = pendingResume;
          pendingResume = null;
          if (!expanded && elements.has(id) && status.get(id)?.progress.state === 'translation') void toggleTranslation(id);
        }
      }

      function updateProvider() {
        seriesTranslation.hidden = mode==='english';
        write(el('.ds-series-provider-label'), provider.value ? providerLabels[provider.value] + ' for alle' : 'Vælg pr. afsnit');
        const available = [...provider.options].some(o => o.value && !o.disabled);
        const detail = isOpenAi(provider.value)
          ? 'Bruges ved manglende spor. ' + openAiNotice
          : provider.value ? 'Tjenesten bruges, hvis et valgt afsnit mangler ' + outputModes[mode].targets + '.'
          : available ? 'Du vælger en tjeneste på det enkelte afsnit, hvis det skal oversættes.'
          : 'Tilslut en tjeneste under Dashboard → Plugins → DualSub.';
        const priceShown = [...services.querySelectorAll('[data-price]')].some(node => node.textContent);
        write(el('.ds-series-provider-note'),[priceShown ? priceBasis : '',detail].filter(Boolean).join(' '));
        render();
      }

      function updateSeriesServiceStatus() {
        updateProviderOptions(provider, providerStatuses, ' for alle');
        for (const node of services.querySelectorAll('[data-service]')) {
          const option = [...provider.options].find(o => o.value === node.dataset.service);
          showProviderStatus(node, providerState(providerStatuses, option.value, !option.disabled));
        }
      }

      async function loadProviders() {
        try {
          const choices = await request('translation/options',{signal:life.signal});
          const byId = new Map(choices.map(choice=>[choice.id,choice]));
          for (const option of [...provider.options].slice(1)) {
            const choice = byId.get(option.value);
            option.hidden = !choice;
            option.disabled = !choice?.configured;
          }
          for (const node of services.querySelectorAll('[data-service]'))
            node.closest('li').hidden = !byId.has(node.dataset.service);
          updatePriceLabels(services,byId);
          updateSeriesServiceStatus();
          services.hidden = false;
          updateProvider();
          void refreshProviderStatus();
        } catch(e) {
          if (e.name!=='AbortError') write(el('.ds-series-provider-note'),'Tjenesterne kunne ikke hentes. Du kan vælge pr. afsnit.');
        }
      }

      function update(next) {
        entries = next;
        status.clear();
        for (const e of entries) {
          status.set(e.id,e);
          if (inProgress(e.progress.state)) trackedByMode[mode].add(e.id);
        }
        loading = false;
        render();
      }

      function watch(delay=1500) {
        clearTimeout(timer);
        if (entries.some(e=>inProgress(e.progress.state))) timer = setTimeout(refresh,delay);
        else if (entries.some(e=>lookupInProgress(e.lookup))) timer = setTimeout(refresh,Math.max(delay,3500));
      }
      async function refresh() {
        const ticket = ++revision;
        clearTimeout(timer);
        try {
          const next = await request(withMode(path+'/episodes',mode),{signal:life.signal});
          if (ticket!==revision || life.signal.aborted) return;
          showError('');
          update(next);
          watch();
        } catch (e) {
          if (ticket!==revision || life.signal.aborted) return;
          note.hidden = true;
          showError(e.message);
          watch(4500);
        }
      }

      el('.ds-series-name').textContent = series.Name;
      season.onchange = () => {
        timingFollowUp.clear();
        render();
        scroller.scrollTop = 0;
      };
      provider.onchange = updateProvider;
      timingReference.onchange = render;
      seriesTranslation.ontoggle = refreshProviderStatus;
      modePicker.onchange = ({target}) => {
        mode=target.value;
        pendingResume=null;
        chosen.clear();choices.clear();timingFollowUp.clear();status.clear();entries=[];loading=true;
        showError('');updateProvider();
        void refresh();
      };
      list.onchange = ({target}) => {
        if (!target.matches('.ds-episode-check')) return;
        if (target.checked) {
          chosen.add(target.value);
          if (expanded?.input === target) saveEpisodeChoice(expanded);
        }
        else chosen.delete(target.value);
        render();
      };
      selectAll.onclick = () => {
        const selectable = current().filter(canSelectSeason);
        const allSelected = selectable.every(e=>chosen.has(e.id));
        for (const e of selectable) {
          if (allSelected) chosen.delete(e.id);
          else chosen.add(e.id);
        }
        if (!allSelected) seriesTranslation.open = false;
        render();
      };
      batchTiming.onclick = () => {
        if (sending) return;
        for (const {id,order} of timingChoices()) choices.set(id,order);
        collapseTranslation();
        render();
        (submit.disabled ? selection : submit).focus({preventScroll:true});
      };
      function showApproval(reviews) {
        pendingApproval = reviews;
        confirmApproval.hidden = !reviews;
        selection.parentElement.hidden = submit.hidden = seriesBody.inert = Boolean(reviews);
        if (reviews) {
          write(confirmTitle, 'Gem ' + (reviews.length === 1 ? '1 afsnit' : reviews.length + ' afsnit') + ' med den viste timing?');
          confirmBack.focus({preventScroll:true});
        } else {
          (approve.hidden ? selection : approve).focus({preventScroll:true});
        }
      }
      approve.onclick = () => {
        const reviews = selectedReviews();
        if (!sending && reviews.length) showApproval(reviews);
      };
      confirmBack.onclick = () => showApproval(null);
      el('.ds-confirm-save').onclick = () => {
        const reviews = pendingApproval;
        if (!reviews || sending) return;
        showApproval(null);
        void sendEpisodeJobs('approve-timing',reviews);
      };
      panel.addEventListener('cancel',event=>{
        if (!pendingApproval) return;
        event.preventDefault();
        showApproval(null);
      });
      async function sendEpisodeJobs(endpoint, payload, openResume = null) {
        if (sending) return;
        sending = true;
        revision++;
        clearTimeout(timer);
        showError('');
        render();
        try {
          const results = await request(withMode(path+'/'+endpoint,mode),{
            method:'POST',body:JSON.stringify(payload),signal:life.signal
          });
          if (life.signal.aborted) return;
          pendingResume = openResume;
          for (const {id,progress} of results) {
            status.get(id).progress = progress;
            trackedByMode[mode].add(id);
            chosen.delete(id);
            choices.delete(id);
            if (endpoint==='queue' && payload.checkTiming?.includes(id)) timingFollowUp.add(id);
          }
          const skipped = results.filter(result=>result.accepted===false).length;
          if (skipped) showError(skipped===1 ? 'Timingen for et afsnit er ændret. Åbn prøven igen.'
            : 'Timingen for ' + skipped + ' afsnit er ændret. Åbn prøverne igen.');
        } catch (e) {
          if (!life.signal.aborted) showError(e.message);
        } finally {
          sending = false;
          if (!life.signal.aborted) { render(); watch(); }
        }
      }
      function queueEpisodes(ids, translationProvider, openResume = null) {
        if (!ids.length || sending) return;
        const timingChecks = ids.filter(needsTiming);
        const payload = {episodes:ids,provider:timingChecks.length===ids.length ? null : translationProvider};
        if (commonReference()) payload.timingReference = commonReference();
        if (timingChecks.length) payload.checkTiming = timingChecks;
        const repeat = ids.filter(canRetranslate);
        if (repeat.length) payload.retranslate = repeat;
        for (const id of ids) {
          if (openResume) continue;
          if (choices.has(id)) {
            const {sourceLabel,batchTiming,...order} = choices.get(id);
            (payload.choices ??= []).push({id,order});
          } else {
            const saved = savedChoice(status.get(id));
            if (saved) (payload.resumeSaved ??= []).push({id,choice:{provider:saved.provider,source:saved.source}});
          }
        }
        return sendEpisodeJobs('queue',payload,openResume);
      }
      submit.onclick = () => {
        seriesTranslation.open = false;
        timingPanel.open = false;
        const ids = [...chosen];
        const service = mode==='english' ? null : provider.value || null;
        const openChoices = !service && ids.length===1 && canRetranslate(ids[0]) ? ids[0] : null;
        void queueEpisodes(ids,service,openChoices);
      };
      el('.ds-reload').onclick = () => { if (!sending) void refresh(); };
      el('.ds-close').onclick = () => panel.close();
      panel.addEventListener('close',() => {
        life.abort();
        clearTimeout(timer);
        panel.remove();
        activePanel = null;
        if (trigger.isConnected) trigger.focus();
      },{once:true});
      panel.showModal();
      el('.ds-close').focus();
      await Promise.all([refresh(), loadProviders()]);
    } catch (e) {
      if (panel.open) panel.close();
      else { panel.remove(); activePanel = null; }
      window.Dashboard?.alert?.(e.message);
    }
  }

  const labelByState = {
    queued:'Undertekster i kø', working:'Arbejder med undertekster …', ready:'Undertekster klar', saved:'Undertekster gemt',
    translation:'Vælg oversættelse', interrupted:'Fortsæt undertekster', canceled:'Dual-sub', unverified:'Tjek timing', missing:'Mangler undertekster', failed:'Prøv dual-sub igen'
  };
  const itemId = /^[a-f\d]{32}$|^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/i;
  function monitorButton(button, view, videoId) {
    const label=button.querySelector('span');
    let connection, timer, lastId;
    const modes = new Map();
    const modeFor = id => {
      const linked = new URLSearchParams(location.hash.split('?')[1]||'').get('dualsub');
      return modes.get(id) ?? (Object.hasOwn(outputModes,linked) ? linked : defaultMode);
    };
    const select = (id,mode) => modes.set(id,mode);
    function currentId() {
      const selected=view.querySelector('.selectSource')?.value;
      return itemId.test(selected ?? '') ? selected : videoId;
    }
    async function refreshSubtitles(id, signal) {
      const source = view.querySelector('.selectSource');
      const list = view.querySelector('.selectSubtitles');
      const sourceId = source?.value;
      const off = list?.querySelector('option[value="-1"]');
      if (!sourceId || !off || id!==currentId()) return;

      const client = api();
      const item = await client.getItem(client.getCurrentUserId(),id).catch(() => {
        throw Error('Jellyfin kunne ikke opdatere undertekstlisten. Prøv igen, eller genåbn siden.');
      });
      if (signal.aborted || !list.isConnected || view.classList.contains('hide') || source.value!==sourceId) return;

      const media = item.MediaSources?.find(entry=>entry.Id===sourceId);
      if (!media?.MediaStreams) return;
      // Use Jellyfin's stream indices and ordering, including when a new external file shifts an existing index.
      const tracks = media.MediaStreams.filter(stream=>stream.Type==='Subtitle').sort((a,b)=>
        Number(!!a.IsExternal)-Number(!!b.IsExternal) ||
        Number(!!b.IsForced)-Number(!!a.IsForced) ||
        Number(!!b.IsDefault)-Number(!!a.IsDefault) || a.Index-b.Index);
      const previous = list.selectedOptions[0];
      const options = [new Option(off.text,'-1'),...tracks.map(track=>new Option(track.DisplayTitle,String(track.Index)))];
      if (options.length===list.length &&
          options.every((option,index)=>option.value===list[index].value && option.text===list[index].text)) return;
      const selected = options.find(option=>option.value===previous?.value && option.text===previous.text) ??
        options.find(option=>option.text===previous?.text) ??
        options.find(option=>option.value===String(media.DefaultSubtitleStreamIndex)) ?? options[0];
      list.replaceChildren(...options);
      list.value = selected.value;
      list.disabled = !tracks.length;
      list.closest('.selectSubtitlesContainer')?.classList.toggle('hide',!tracks.length);
    }
    function pause() {
      clearTimeout(timer);
      connection?.abort();
    }
    function show(id, status, mode = modeFor(id)) {
      if (id!==currentId() || mode!==modeFor(id) || ['style','review'].includes(status.state)) return;
      lastId=id;
      button.dataset.jobState=status.state || 'idle';
      const text=labelByState[status.state] || 'Dual-sub';
      if (label.textContent!==text) label.textContent=text;
      button.title=status.message || 'Vælg undertekstsprog';
    }
    function refresh() {
      pause();
      const id=currentId();
      const mode=modeFor(id);
      const requestLife=new AbortController();
      connection=requestLife;
      if (lastId!==id) show(id,{});
      const isCurrent=()=>button.isConnected && !view.classList.contains('hide') &&
        !requestLife.signal.aborted && id===currentId() && mode===modeFor(id);
      async function status() {
        if (!isCurrent()) return;
        try {
          const next=await request(withMode(videoPath(id),mode),{signal:requestLife.signal});
          if (!isCurrent()) return;
          show(id,next,mode);
          if (inProgress(next.state)) timer=setTimeout(status,1800);
        } catch(e) {
          if (e.name!=='AbortError' && isCurrent() && inProgress(button.dataset.jobState))
            timer=setTimeout(status,4000);
        }
      }
      void status();
    }
    const editionChanged=e=>{ if(e.target.classList?.contains('selectSource'))refresh(); };
    view.addEventListener('change',editionChanged);
    return { currentId, refreshSubtitles, refresh, pause, show, modeFor, select,
      dispose(){pause();view.removeEventListener('change',editionChanged);}
    };
  }

  const pending=new WeakMap();
  const buttons=new WeakMap();
  async function attach(view,id){
    const bar=view?.querySelector('.mainDetailButtons');
    if(!bar || !itemId.test(id ?? '') || !api() || pending.get(bar)===id)return;
    const old=bar.querySelector('.ds-launch');
    if (old?.dataset.itemId===id) {
      if(!activePanel) buttons.get(old)?.refresh();
      return;
    }
    if (old) { buttons.get(old)?.dispose(); old.remove(); }
    pending.set(bar,id);
    try{
      const [item,user]=await Promise.all([api().getItem(api().getCurrentUserId(),id),api().getCurrentUser()]);
      if (!(isVideo(item) || item?.Type==='Series') ||
          !(user?.Policy?.EnableSubtitleManagement || user?.Policy?.IsAdministrator) ||
          pending.get(bar)!==id || !bar.isConnected) return;
      const btn=document.createElement('button');btn.className='ds-launch';btn.type='button';btn.title='Vælg undertekstsprog';
      const showUsage = !!user.Policy.IsAdministrator;
      btn.dataset.itemId=id;
      btn.innerHTML='<i class="ds-cc" aria-hidden="true"></i><span aria-live="polite">Dual-sub</span>';
      bar.append(btn);
      if (item.Type==='Series') {
        btn.querySelector('span').textContent='Vælg afsnit';
        btn.title='Vælg afsnit og undertekstsprog';
        btn.onclick=()=>openSeries(item,btn,showUsage);
        return;
      }
      const status=monitorButton(btn,view,item.Id);
      buttons.set(btn,status);
      btn.onclick=async()=>{
        const selected=status.currentId();
        if(selected!==item.Id){
          try{const version=await api().getItem(api().getCurrentUserId(),selected);if(isVideo(version)){open(version,btn,status,undefined,false,showUsage);return;}}catch{}
          if(window.Dashboard?.alert)window.Dashboard.alert('Den valgte udgave kunne ikke åbnes. Åbn den ønskede udgave, og prøv igen.');
          return;
        }
        open(item,btn,status,undefined,false,showUsage);
      };
      status.refresh();
    }catch{}finally{if(pending.get(bar)===id)pending.delete(bar);}
  }
  const fromHash=()=>new URLSearchParams(location.hash.split('?')[1]||'').get('id');
  function locate(){const v=document.querySelector('#itemDetailPage:not(.hide),.itemDetailPage:not(.hide)');if(v)attach(v,fromHash());}
  document.addEventListener('viewshow',e=>{const v=e.target;if(v?.matches?.('#itemDetailPage,.itemDetailPage'))attach(v,e.detail?.params?.id||fromHash());});
  window.addEventListener('hashchange',()=>setTimeout(locate,150));
  queueMicrotask(locate);
})();
