/* Web-only controls. Original documents stay on disk; reading and import run on the C# worker. */
(() => {
  const runtime = window.finplanRuntime;
  const byId = id => document.getElementById(id);
  const bytes = value => {
    const n = Number(value), unit = n >= 1e9 ? [1e9, 'ГБ'] : n >= 1e6 ? [1e6, 'МБ'] : n >= 1e3 ? [1e3, 'КБ'] : [1, 'байт'];
    return new Intl.NumberFormat('ru-RU', {maximumFractionDigits: 3}).format(n / unit[0]) + ' ' + unit[1];
  };
  const datasetId = location.pathname?.match(/\/datasets\/([^/]+)\//)?.[1] || 'initial';
  const headers = () => ({'X-FinPlan-Token': runtime.token});
  const savedKey = 'finplan-document-jobs';
  let remembered = [], volumeOffset = 0, volumeCount = 0, generationToOpen = null;
  try { remembered = JSON.parse(localStorage.getItem(savedKey) || '[]').filter(x => /^[a-f0-9]{32}$/.test(x.id) && ['generation','reading','import'].includes(x.kind)).slice(-8); } catch {}
  function remember(id, kind) {
    remembered = [...remembered.filter(x => x.id !== id), {id, kind}].slice(-8);
    try { localStorage.setItem(savedKey, JSON.stringify(remembered)); } catch {}
  }
  function forget(id) {
    remembered = remembered.filter(job => job.id !== id);
    try { localStorage.setItem(savedKey, JSON.stringify(remembered)); } catch {}
  }
  function saveTarget() {
    try { localStorage.setItem('finplan-volume-target', JSON.stringify({value: byId('volume-target').value, unit: byId('volume-unit').value, operation: byId('volume-operation').value})); } catch {}
  }
  function targetBytes(value, unit, minimum = 20000000n) {
    if (!/^\d+(?:[.,]\d{1,3})?$/.test(String(value))) throw Error('Укажите положительное число, до трёх знаков после запятой.');
    const [whole, fraction = ''] = String(value).replace(',', '.').split('.');
    const factor = unit === 'MB' ? 1000000n : 1000000000n;
    const result = BigInt(whole) * factor + BigInt(fraction.padEnd(3, '0')) * factor / 1000n;
    if (result < minimum || result > BigInt(Number.MAX_SAFE_INTEGER)) throw Error(`Минимальный объём ${minimum / 1000000n} МБ. Укажите объём в пределах свободного места.`);
    return Number(result);
  }
  // Exposed only to make unit conversion independently testable without running the server.
  window.finplanDocumentTools = {targetBytes};
  function setSourceKind() {
    const generated = byId('read-source-kind').value === 'generated';
    byId('read-upload-field').hidden = generated; byId('read-generated-field').hidden = !generated;
  }
  byId('read-generated').innerHTML = BASE.documents.map(d => `<option value="${esc(d.path)}">${esc(d.path.split('/').pop())}</option>`).join('');
  byId('read-source-kind').onchange = setSourceKind; setSourceKind();
  const fields = {company:'Компания',contract:'Номер договора',contract_date:'Дата договора',invoice:'Номер счёта',invoice_date:'Дата счёта',act:'Номер акта',recognized_date:'Дата признания',counterparty_id:'ID контрагента',counterparty:'Контрагент',currency:'Валюта',amount:'Сумма',account:'Счёт компании',direction:'Направление',due:'Срок оплаты',scheduled:'Ожидаемая дата',obligation_id:'ID обязательства',pnl_category:'Статья ОПиУ',period_start:'Начало периода',period_end:'Конец периода',opening:'Входящий остаток',incoming:'Поступления',outgoing:'Списания',closing:'Исходящий остаток'};
  const types = {unrecognized:'Требуется исправить исходный файл',contract:'Договор',invoice:'Счёт',act:'Акт',bank_statement:'Выписка',plan:'План'};
  let previewJob = null, importToOpen = null, previewApplicable = false;
  function showPreview(id, preview) {
    previewApplicable = preview.files.every(file=>file.document.can_apply !== false);
    previewJob = id; byId('read-confirmed').checked = false; byId('read-apply').disabled = true;
    byId('read-result').innerHTML = preview.files.map((file, i) => {
      const d = file.document;
      return `<details name="read-preview-file"${i === 0 ? ' open' : ''}><summary>${esc(file.name)} · ${esc(types[d.type] || d.type)}</summary><p>${file.replaces.length ? 'Будут заменены прежние представления документа: '+file.replaces.map(esc).join(', ') : 'Будет добавлен новый документ.'}</p>` +
        (d.warnings.length ? `<div class="notice">${d.warnings.map(esc).join('<br>')}</div>` : '') +
        `<div class="scroll"><table data-fin-grid><thead><tr><th>Поле</th><th>Прочитанное значение</th><th>Источник в файле</th></tr></thead><tbody>${d.fields.map(f=>`<tr><td>${esc(fields[f.name] || f.name)}</td><td>${esc(f.value)}</td><td>${esc(f.location)}</td></tr>`).join('')}</tbody></table></div>` +
        (d.rows.length ? `<p>Записей в таблице: ${Math.max(0,d.rows.length-1)}. Ниже первые 100 строк.</p><div class="scroll"><table data-fin-grid><tbody>${d.rows.slice(0,101).map((row,i)=>`<tr>${row.map(v=>`<${i?'td':'th'}>${esc(v)}</${i?'td':'th'}>`).join('')}</tr>`).join('')}</tbody></table></div>` : '') + '</details>';
    }).join('');
    byId('read-apply-box').hidden = false;
  }
  if (runtime) window.finplanReviewJob = async id => {
    if (!/^[a-f0-9]{32}$/i.test(id)) throw Error('Задание не найдено.');
    const response = await fetch('/api/jobs/' + id, {cache: 'no-store'});
    const job = response.ok ? await response.json() : null;
    const preview = job?.result?.preview;
    if (job?.state !== 'succeeded' || preview?.dataset_id !== datasetId)
      throw Error('Нет готового предпросмотра для текущего набора.');
    navigate('reader');
    showPreview(id, preview);
    byId('read-status').textContent = 'Проверьте извлечённые данные перед применением.';
  };
  byId('read-confirmed').onchange = () => { byId('read-apply').disabled = !byId('read-confirmed').checked || !previewJob || !previewApplicable; };
  if (BASE.ingestion) {
    byId('ingestion-summary').textContent = `Обработано ${BASE.ingestion.documents} документов: ${BASE.ingestion.formats.map(s=>s.toUpperCase()).join(', ')}. Финансовые поля прочитаны из файлов; актуальность извлечения проверяется по SHA-256.`;
    byId('ingestion-warnings').hidden = !BASE.ingestion.warnings.length;
    byId('ingestion-warning-list').innerHTML = BASE.ingestion.warnings.map(w=>`<p>${esc(w)}</p>`).join('');
  }
  try {
    const saved = JSON.parse(localStorage.getItem('finplan-volume-target') || 'null');
    if (saved && /^(MB|GB)$/.test(saved.unit)) {
      byId('volume-target').value = saved.value; byId('volume-unit').value = saved.unit;
      if (['replace', 'add', 'remove'].includes(saved.operation)) byId('volume-operation').value = saved.operation;
    }
  } catch {}
  const startDate = byId('volume-start'), endDate = byId('volume-end');
  const isoDate = (year, month, day) => [String(year).padStart(4, '0'), String(month).padStart(2, '0'), String(day).padStart(2, '0')].join('-');
  function daysInMonth(year, month) {
    if (month === 2) return year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0) ? 29 : 28;
    return [4, 6, 9, 11].includes(month) ? 30 : 31;
  }
  function periodLimit(start) {
    const [year, month, day] = start.split('-').map(Number);
    return year > 9996 ? '9999-12-31' : isoDate(year + 3, month, Math.min(day, daysInMonth(year + 3, month)));
  }
  function updatePeriod() {
    endDate.min = new Date(Date.parse(startDate.value) + 86400000).toISOString().slice(0, 10);
    endDate.max = periodLimit(startDate.value);
    endDate.value = endDate.value < endDate.min ? endDate.min : endDate.value > endDate.max ? endDate.max : endDate.value;
  }
  startDate.min = '0001-01-01';
  startDate.max = '9999-12-30';
  startDate.value = BASE.opening_date;
  endDate.value = BASE.end;
  startDate.onchange = () => {
    if (startDate.value < startDate.min || startDate.value > startDate.max) return;
    updatePeriod();
    window.syncFinplanDates?.();
  };
  updatePeriod();

  function decorateDate(input) {
    const picker = document.createElement('span');
    picker.className = 'date-picker';
    picker.innerHTML = `<button type="button" class="date-trigger" aria-expanded="false" aria-controls="${input.id}-picker"><span></span><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" aria-hidden="true"><rect x="3" y="5" width="18" height="16" rx="3"/><path d="M7 3v5m10-5v5M3 10h18"/></svg></button>
      <span class="date-panel" id="${input.id}-picker" role="group" aria-label="${input.dataset.calendarLabel}" hidden>
        <span class="date-nav"><button type="button" aria-label="Предыдущий месяц">‹</button><select aria-label="Месяц"></select><input type="number" inputmode="numeric" aria-label="Год"><button type="button" aria-label="Следующий месяц">›</button></span>
        <span class="date-grid"></span>
      </span>`;
    input.after(picker);
    input.hidden = true;
    const trigger = picker.querySelector('.date-trigger'), panel = picker.querySelector('.date-panel');
    const [prev, next] = panel.querySelectorAll('button');
    const monthSelect = panel.querySelector('select'), yearInput = panel.querySelector('input'), grid = panel.querySelector('.date-grid');
    const months = ['Январь', 'Февраль', 'Март', 'Апрель', 'Май', 'Июнь', 'Июль', 'Август', 'Сентябрь', 'Октябрь', 'Ноябрь', 'Декабрь'];
    const weekdays = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'].map(day => `<span class="date-weekday">${day}</span>`).join('');
    const today = new Date();
    const todayIso = isoDate(today.getFullYear(), today.getMonth() + 1, today.getDate());
    let year, month;
    const sync = () => {
      const label = input.value.split('-').reverse().join('.');
      trigger.firstElementChild.textContent = label;
      trigger.setAttribute('aria-label', input.dataset.calendarLabel + ', ' + label);
    };
    function close(focus = false) {
      panel.hidden = true;
      trigger.setAttribute('aria-expanded', 'false');
      if (focus) trigger.focus();
    }
    function renderMonth() {
      const min = input.min.slice(0, 7), max = input.max.slice(0, 7);
      const currentMonth = isoDate(year, month, 1).slice(0, 7);
      monthSelect.innerHTML = months.map((name, i) => {
        const key = isoDate(year, i + 1, 1).slice(0, 7);
        return `<option value="${i + 1}" ${key < min || key > max ? 'disabled' : ''}>${name}</option>`;
      }).join('');
      monthSelect.value = month;
      yearInput.min = min.slice(0, 4);
      yearInput.max = max.slice(0, 4);
      yearInput.value = year;
      prev.disabled = currentMonth <= min;
      next.disabled = currentMonth >= max;
      const first = new Date(isoDate(year, month, 1)).getUTCDay();
      grid.innerHTML = weekdays + '<span class="date-empty" aria-hidden="true"></span>'.repeat((first + 6) % 7) +
        Array.from({length: daysInMonth(year, month)}, (_, i) => {
          const date = isoDate(year, month, i + 1);
          return `<button type="button" class="date-day" data-picker-date="${date}" aria-label="${i + 1} · ${months[month - 1]} · ${year}" aria-pressed="${date === input.value}" ${date === todayIso ? 'aria-current="date"' : ''} ${date < input.min || date > input.max ? 'disabled' : ''}>${i + 1}</button>`;
        }).join('');
    }
    function showMonth(nextYear, nextMonth) {
      const first = isoDate(nextYear, nextMonth, 1).slice(0, 7);
      const visible = first < input.min.slice(0, 7) ? input.min : first > input.max.slice(0, 7) ? input.max : first;
      [year, month] = visible.split('-').map(Number);
      renderMonth();
    }
    prev.onclick = () => showMonth(month === 1 ? year - 1 : year, month === 1 ? 12 : month - 1);
    next.onclick = () => showMonth(month === 12 ? year + 1 : year, month === 12 ? 1 : month + 1);
    monthSelect.onchange = () => showMonth(year, Number(monthSelect.value));
    yearInput.onchange = () => showMonth(Math.max(Number(yearInput.min), Math.min(Number(yearInput.max), Number(yearInput.value) || year)), month);
    yearInput.onkeydown = event => {
      if (event.key === 'Enter') { event.preventDefault(); yearInput.blur(); }
    };
    trigger.onclick = () => {
      if (!panel.hidden) return close(true);
      const [selectedYear, selectedMonth] = input.value.split('-').map(Number);
      showMonth(selectedYear, selectedMonth);
      panel.hidden = false;
      trigger.setAttribute('aria-expanded', 'true');
      panel.style.left = '0px';
      panel.style.left = Math.min(0, window.innerWidth - panel.getBoundingClientRect().right - 12) + 'px';
      (grid.querySelector('[aria-pressed="true"]') || monthSelect).focus();
    };
    grid.onclick = event => {
      const button = event.target.closest('button[data-picker-date]');
      if (!button || button.disabled) return;
      input.value = button.dataset.pickerDate;
      input.dispatchEvent(new Event('change', {bubbles: true}));
      sync();
      close(true);
    };
    picker.addEventListener('keydown', event => {
      if (event.key === 'Escape' && !panel.hidden) close(true);
    });
    document.addEventListener('pointerdown', event => { if (!picker.contains(event.target)) close(); });
    sync();
    return sync;
  }
  if (typeof document.createElement === 'function' && typeof startDate.after === 'function') {
    const pickers = [byId('asof'), byId('forecast-end'), startDate, endDate].map(decorateDate);
    window.syncFinplanDates = () => pickers.forEach(sync => sync());
  }
  byId('volume-target').onchange = saveTarget; byId('volume-unit').onchange = saveTarget;
  function updateOperation() {
    const action = byId('volume-operation').value || 'replace';
    byId('volume-period').hidden = action !== 'replace';
    byId('volume-label').textContent = action === 'replace' ? 'Целевой объём' : action === 'add' ? 'Добавить объём' : 'Удалить объём';
    byId('volume-submit').textContent = action === 'replace' ? 'Сгенерировать и заменить' : action === 'add' ? 'Догенерировать данные' : 'Удалить часть данных';
    byId('volume-action-help').textContent = action === 'replace' ? 'Нужно свободное место на новый набор и ещё 5 ГБ. После генерации новый набор заменит открытый.'
      : action === 'add' ? 'Существующие записи сохраняются. Нужно свободное место на добавляемый объём и ещё 5 ГБ.'
      : 'Данные удаляются с конца набора целыми группами связанных записей. Контрольные документы, справочник контрагентов и календарь сохраняются.';
    saveTarget();
  }
  byId('volume-operation').onchange = updateOperation; updateOperation();
  function showChange(total, change) {
    const node = byId('dataset-change');
    node.textContent = change ? `${change.operation === 'add' ? 'Добавлено' : 'Удалено'} ${bytes(Math.abs(total - change.before_bytes))} при запросе ${bytes(change.requested_bytes)}. Было ${bytes(change.before_bytes)}, стало ${bytes(total)}.` : '';
  }
  showChange(BASE.volume?.total_bytes, BASE.volume?.last_change);
  async function loadDatasetSize() {
    const value = byId('dataset-size'), details = byId('dataset-size-details'), button = byId('dataset-size-refresh');
    if (!runtime) {
      button.disabled = true;
      value.textContent = BASE.volume?.total_bytes ? bytes(BASE.volume.total_bytes) : 'Недоступен';
      details.textContent = BASE.volume?.total_bytes
        ? 'Размер сохранён при генерации. Для измерения файлов на диске запустите веб-приложение.'
        : 'Для измерения размера файлов запустите веб-приложение.';
      return;
    }
    button.disabled = true;
    try {
      const response = await fetch(`/api/datasets/${datasetId}/size`, {cache: 'no-store'});
      if (!response.ok) throw Error('Не удалось измерить размер открытого набора. Повторите попытку.');
      const data = await response.json();
      if (!Number.isSafeInteger(data.total_bytes) || !Number.isSafeInteger(data.files)) throw Error('Не удалось получить размер файлов. Повторите попытку.');
      value.textContent = bytes(data.total_bytes);
      details.textContent = `${Number(data.files).toLocaleString('ru-RU')} файлов в открытом наборе.`;
      if (Number.isSafeInteger(data.removable_bytes)) details.textContent += ` Из корпуса можно удалить до ${bytes(Math.floor(data.removable_bytes / 1000000) * 1000000)}.`;
      if (data.cleanup_warning) details.textContent += ' ' + data.cleanup_warning;
      showChange(data.total_bytes, data.last_change);
    } catch (error) { value.textContent = 'Недоступен'; details.textContent = error.message; }
    finally { button.disabled = false; }
  }
  byId('dataset-size-refresh').onclick = loadDatasetSize;
  loadDatasetSize();
  function offline(status) { byId(status).textContent = 'Для обработки файлов запустите приложение через ▶ в Rider или как локальное веб-приложение .NET.'; }
  function jobUi(job) {
    const generation = job.kind === 'generation', importing = job.kind === 'import';
    const active = job.state === 'running' || job.state === 'queued';
    const status = byId(generation ? 'volume-status' : 'read-status');
    if (generation && active) generationToOpen = job.id;
    if (importing && active) importToOpen = job.id;
    byId(generation ? 'volume-submit' : 'read-submit').disabled = active;
    if (generation) byId('volume-operation').disabled = active;
    if (importing) byId('read-apply').disabled = active;
    const cancel = byId(generation ? 'volume-cancel' : 'read-cancel'); cancel.hidden = !active;
    cancel.onclick = async () => {
      const response = await fetch('/api/jobs/'+job.id,{method:'DELETE',headers:headers()});
      if(response.ok){cancel.disabled=true;status.textContent='Отменяем задание…';}
    };
    cancel.disabled = false; status.textContent = job.error || job.message;
    if (generation && job.target_bytes) {
      byId('volume-progress').hidden = false; byId('volume-progress').value = Math.min(100,job.bytes/job.target_bytes*100);
      if(active) status.textContent += ' · '+bytes(job.bytes)+' из '+bytes(job.target_bytes)+' · обязательств: '+Number(job.obligations).toLocaleString('ru-RU');
    }
    if (job.state === 'succeeded' && job.result) {
      if(generation || importing) {
        forget(job.id);
        if(generation) {byId('volume-progress').value=100;byId('volume-result').innerHTML='';}
        if((generation && generationToOpen===job.id)||(importing && importToOpen===job.id)) {status.textContent='Готово. Открываем текущий набор…';location.assign(job.result.url);}
        else status.textContent='Изменения уже применены. Откройте текущий набор.';
      } else if(job.result.preview) showPreview(job.id,job.result.preview);
    }
    return active;
  }
  async function poll(id,kind) {
    try {
      const response=await fetch('/api/jobs/'+id,{cache:'no-store'});
      if(!response.ok) throw Error('Задание не найдено. Повторите обработку.');
      if(jobUi(await response.json())) setTimeout(()=>poll(id,kind),1000);
    } catch(error) {
      byId(kind==='generation'?'volume-status':'read-status').textContent=error.message+' Статус проверится повторно после восстановления соединения.';
      setTimeout(()=>poll(id,kind),5000);
    }
  }
  byId('read-form').onsubmit=async event=>{
    event.preventDefault();if(!runtime){offline('read-status');return;}
    byId('read-submit').disabled=true;byId('read-result').innerHTML='';byId('read-apply-box').hidden=true;previewJob=null;
    byId('read-status').textContent='Читаем финансовые поля документов…';
    try {
      const form=new FormData();form.append('datasetId',datasetId);
      if(byId('read-source-kind').value==='upload') {
        const files=[...byId('read-upload').files];
        if(!files.length)throw Error('Выберите документы по шаблонам проекта.');
        if(files.length>100 || files.reduce((n,f)=>n+f.size,0)>100000000)throw Error('Можно загрузить до 100 файлов общим размером 100 МБ.');
        files.forEach(file=>form.append('files',file));
      } else form.append('source',byId('read-generated').value);
      form.append('ocr',byId('read-ocr').value);form.append('languages',byId('read-languages').value);
      const response=await fetch('/api/jobs/read',{method:'POST',headers:headers(),body:form});
      const job=await response.json();if(!response.ok)throw Error(job.error||'Не удалось прочитать документы.');
      remember(job.id,'reading');jobUi(job);poll(job.id,'reading');
    } catch(error){byId('read-status').textContent=error.message;byId('read-submit').disabled=false;}
  };
  byId('read-apply').onclick=async()=>{
    if(!runtime||!previewJob||!previewApplicable||!byId('read-confirmed').checked)return;
    byId('read-apply').disabled=true;
    try {
      const response=await fetch('/api/jobs/'+previewJob+'/apply',{method:'POST',headers:{...headers(),'Content-Type':'application/json'},body:JSON.stringify({confirmed:true})});
      const job=await response.json();if(!response.ok)throw Error(job.error||'Не удалось применить документы.');
      remember(job.id,'import');jobUi(job);poll(job.id,'import');
    } catch(error){byId('read-status').textContent=error.message;byId('read-apply').disabled=false;}
  };
  byId('volume-form').onsubmit = async event => {
    event.preventDefault(); if (!runtime) { offline('volume-status'); return; }
    const button = byId('volume-submit'); button.disabled = true; byId('volume-result').innerHTML = '';
    try {
      const operation = byId('volume-operation').value || 'replace';
      const target = targetBytes(byId('volume-target').value, byId('volume-unit').value, operation === 'replace' ? 20000000n : 1000000n); saveTarget();
      if (operation === 'replace' && (startDate.value < startDate.min || startDate.value > startDate.max || endDate.value < endDate.min || endDate.value > endDate.max))
        throw Error('Выберите даты периода продолжительностью до трёх лет.');
      const response = await fetch(operation === 'replace' ? '/api/jobs/generate' : '/api/jobs/resize', {method: 'POST', headers: {...headers(), 'Content-Type': 'application/json'},
        body: JSON.stringify(operation === 'replace' ? {targetBytes: target, startDate: startDate.value, endDate: endDate.value} : {datasetId, operation, bytes: target})});
      const job = await response.json(); if (!response.ok) throw Error(job.error || 'Не удалось начать генерацию.');
      remember(job.id, 'generation'); jobUi(job); poll(job.id, 'generation');
    } catch (error) { byId('volume-status').textContent = error.message; button.disabled = false; }
  };
  async function loadVolume() {
    if (!BASE.volume || !runtime) return;
    const response = await fetch(`/api/datasets/${datasetId}/volume?offset=${volumeOffset}&limit=25`);
    if (!response.ok) { byId('volume-summary').textContent = 'Не удалось прочитать манифест корпуса.'; return; }
    const data = await response.json(); volumeCount = data.total;
    byId('volume-summary').textContent = `${data.summary.measured_target?'Размер после импорта':'Цель'}: ${bytes(data.summary.target_bytes)} · фактически: ${bytes(data.summary.total_bytes)} · файлов: ${data.summary.files} · связанных обязательств: ${Number(data.summary.obligations).toLocaleString('ru-RU')}. ${data.scope}`;
    if (data.summary.format_files) byId('volume-summary').textContent += ' Файлы по форматам: ' + Object.entries(data.summary.format_files).map(([format, count]) => format.toUpperCase() + ': ' + Number(count).toLocaleString('ru-RU')).join(' · ') + '.';
    byId('volume-manifest').href = 'volume-manifest.json';
    byId('volume-files').innerHTML = data.files.map(f => `<tr><td><a href="${esc(f.path)}" download>${esc(f.path)}</a></td><td>${esc(f.kind)}</td><td>${Number(f.rows).toLocaleString('ru-RU')}</td><td>${esc(bytes(f.bytes))}</td></tr>`).join('');
    byId('volume-page').textContent = `${volumeOffset + 1}–${Math.min(volumeOffset + 25, volumeCount)} из ${volumeCount}`;
    byId('volume-prev').disabled = volumeOffset === 0; byId('volume-next').disabled = volumeOffset + 25 >= volumeCount;

  }
  byId('volume-prev').onclick = () => { volumeOffset = Math.max(0, volumeOffset - 25); loadVolume().catch(e => byId('volume-summary').textContent = e.message); };
  byId('volume-next').onclick = () => { volumeOffset += 25; loadVolume().catch(e => byId('volume-summary').textContent = e.message); };
  if (runtime) {
    fetch('/api/document-reader').then(r => r.json()).then(info => {
      byId('read-capabilities').textContent = `Чтение DOCX, XLSX, CSV и текстового PDF доступно. OCR: ${info.ocr ? 'доступен' : 'нужны Tesseract и Poppler'}. Языки: ${info.languages.join(', ') || 'не установлены'}.`;
    }).catch(() => byId('read-capabilities').textContent = 'Не удалось проверить, доступно ли распознавание PDF.');
    // Restore at most the last job of each kind after a reload.
    for (const kind of ['reading', 'generation', 'import']) { const job = remembered.filter(x => x.kind === kind).at(-1); if (job) poll(job.id, kind); }
    loadVolume().catch(e => byId('volume-summary').textContent = e.message);
  } else byId('read-capabilities').textContent = 'Загрузка, проверка документов, OCR и генерация доступны при запуске локального веб-приложения.';
})();
