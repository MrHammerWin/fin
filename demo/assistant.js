(() => {
  const runtime = window.finplanRuntime;
  if (!runtime) return;

  const datasetId = location.pathname.match(/\/datasets\/([^/]+)\//)?.[1] || 'initial';
  const form = $('assistant-form'), question = $('assistant-question'), submit = $('assistant-submit');
  const history = $('assistant-history'), clear = $('assistant-clear');
  const sidebar = $('assistant-sidebar'), chatList = $('assistant-chat-list'), newChat = $('assistant-new-chat');
  const chatTitle = $('assistant-chat-title'), chatDialog = $('assistant-chat-dialog');
  const chatName = $('assistant-chat-name'), chatCancel = $('assistant-chat-cancel');
  const chatStatus = $('assistant-chat-status');
  const status = $('assistant-status'), result = $('assistant-result'), open = $('assistant-open');
  const planBox = $('assistant-plan'), confirm = $('assistant-confirm'), dismiss = $('assistant-dismiss');
  const jobBox = $('assistant-job'), jobStatus = $('assistant-job-status'), jobOpen = $('assistant-job-open');
  let watchedJob;
  let chats = [], turns = [], chatId, activeTurn, busy = false;
  const chatsPath = '/api/assistant/chats';
  const labels = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeZone: 'UTC' });
  const labelDate = date => labels.format(new Date(date));
  const setStatus = (message, error = false) => {
    status.textContent = message;
    status.classList.toggle('error', error);
  };
  const checked = response => response.json().catch(() => ({})).then(data => {
    if (!response.ok) throw Error(data.error || 'Помощник недоступен. Попробуйте ещё раз.');
    return data;
  });
  const post = (path, payload) => fetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-FinPlan-Token': runtime.token },
    body: JSON.stringify(payload)
  }).then(checked);
  const chatRequest = (path, method = 'GET', payload) => fetch(path, {
    method, cache: 'no-store', headers: { 'X-FinPlan-Token': runtime.token, 'Content-Type': 'application/json' },
    body: payload === undefined ? undefined : JSON.stringify(payload)
  }).then(checked);

  function localUrl(value) {
    if (typeof value !== 'string' || !value.startsWith('/datasets/')) return null;
    const url = new URL(value, location.origin);
    return url.origin === location.origin ? url : null;
  }

  function reviewDocuments(id) {
    if (!window.finplanReviewJob) throw Error('Не удалось открыть проверку документов.');
    return window.finplanReviewJob(id);
  }

  async function follow(nav, obligationId) {
    if (!Object.hasOwn(pages, nav.page)) throw Error('Раздел не найден.');
    if (nav.page === 'reader' && nav.jobId) {
      await reviewDocuments(nav.jobId);
    }
    const day = nav.day || 'all';
    const currency = $('currency');
    if (nav.page === 'obligations') {
      const filter = $('date-filter');
      if (day !== 'all' && !Array.from(filter.options).some(option => option.value === day)) {
        filter.add(new Option(dateLabel(day), day));
      }
      $('status-filter').value = nav.status || 'all';
      $('obligation-search').value = obligationId || nav.query || '';
      selected = day;
    }
    const changeCurrency = nav.currency && nav.currency !== mode &&
      Array.from(currency.options).some(option => option.value === nav.currency);
    if (changeCurrency) {
      currency.value = nav.currency;
      render();
    } else if (nav.page === 'obligations') {
      showDay(day);
    }
    navigate(nav.page);
    if (obligationId) await openObligation(obligationId);
  }

  function legacyAnswer(data, request) {
    const currency = data.currency === 'TOTAL' ? 'RUB' : data.currency;
    const currencyLabel = data.currency === 'TOTAL' ? 'оценка в RUB' : data.currency;
    const shortfall = data.date && Finance.units(data.closing) < 0n;
    const fields = [
      ['opening', 'Остаток на начало дня'], ['incoming', 'Поступления'],
      ['outgoing', 'Выплаты'], ['closing', 'Остаток на конец дня']
    ];
    return {
      ...data,
      title: data.date
        ? `${shortfall ? 'Кассовый разрыв' : 'Дефицита нет'} ${labelDate(data.date)} · ${currencyLabel}`
        : `Кассовых разрывов нет · ${currencyLabel}`,
      period: `Период прогноза ${labelDate(request.cutoff)} – ${labelDate(request.forecastEnd)}`,
      metrics: data.date ? fields.map(([key, label]) => ({
        id: 'assistant-' + key, label, value: fmt(data[key], currency), negative: key === 'closing' && shortfall
      })) : [],
      minimum: data.minimumDate && data.minimumClosing != null
        ? `Наименьший остаток ${labelDate(data.minimumDate)} составит ${fmt(data.minimumClosing, currency)}.`
        : '',
      navigation: data.date ? { page: 'obligations', day: data.date, currency: data.currency } : null
    };
  }

  function drawTable(host, table, onObligation) {
    host.hidden = !table?.rows?.length;
    host.replaceChildren();
    if (host.hidden) return;
    const sourcePrefix = '/datasets/' + datasetId + '/';
    const sources = table.rows.map(row => {
      const url = localUrl(row.sourceUrl);
      return url && ['documents/', 'bulk/'].some(part => url.pathname.startsWith(sourcePrefix + part)) ? url.pathname : '';
    });
    const hasSource = Boolean(onObligation) && sources.some(Boolean);
    const headers = table.columns.map(label => `<th scope="col">${esc(label)}</th>`).join('');
    const rows = table.rows.map((row, i) => {
      const cells = row.cells.map((value, j) => `<td>${j === 0 && onObligation && row.obligationId
        ? `<button type="button" data-assistant-obligation="${esc(row.obligationId)}">${esc(value)}</button>`
        : esc(value)}</td>`).join('');
      const source = sources[i]
        ? `<a href="${esc(sources[i])}" target="_blank" rel="noopener">Открыть источник</a>`
        : '';
      return `<tr>${cells}${hasSource ? `<td>${source}</td>` : ''}</tr>`;
    }).join('');
    host.innerHTML = `<table data-fin-grid><thead><tr>${headers}${hasSource
      ? '<th scope="col">Источник</th>' : ''}</tr></thead><tbody>${rows}</tbody></table>`;
    host.querySelectorAll('[data-assistant-obligation]').forEach(button => {
      button.onclick = () => onObligation(button.dataset.assistantObligation);
    });
  }

  function renderHistory(pendingQuestion) {
    history.replaceChildren();
    for (const turn of turns) {
      appendMessage('user', turn.question);
      if (turn.id === activeTurn) continue;
      const answer = turn.answer.title ? turn.answer : legacyAnswer(turn.answer, turn);
      const message = appendMessage('assistant', [answer.period, answer.explanation,
        ...(answer.metrics || []).map(metric => `${metric.label} ${metric.value}`),
        answer.minimum, turn.outcome].filter(Boolean).join('\n'), answer.title);
      if (turn.export) message.append(downloadButton(turn));
      if (answer.table?.rows?.length) {
        const details = document.createElement('details');
        const label = document.createElement('summary');
        label.textContent = 'Данные ответа';
        const table = document.createElement('div');
        table.className = 'scroll';
        details.append(label, table);
        details.addEventListener('toggle', () => {
          if (details.open && !table.childElementCount) drawTable(table, answer.table);
        });
        message.append(details);
      }
    }
    if (pendingQuestion) appendMessage('user', pendingQuestion);
    clear.hidden = turns.length === 0;
    history.scrollTop = history.scrollHeight;
  }

  function downloadButton(turn) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'assistant-download';
    button.textContent = turn.export.format === 'csv' ? 'Скачать CSV' : 'Скачать Excel';
    const path = `${chatsPath}/${encodeURIComponent(chatId)}/exports/${encodeURIComponent(turn.id)}`;
    button.onclick = async () => {
      button.disabled = true;
      try {
        const response = await fetch(path, { cache: 'no-store', headers: { 'X-FinPlan-Token': runtime.token } });
        if (!response.ok) await checked(response);
        const url = URL.createObjectURL(await response.blob());
        const link = document.createElement('a');
        link.href = url;
        link.download = turn.export.fileName;
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
      } catch (error) {
        setStatus(error.message || 'Не удалось скачать файл.', true);
      } finally {
        button.disabled = false;
      }
    };
    return button;
  }

  function appendMessage(role, text, title) {
    const message = document.createElement('article');
    message.className = 'assistant-message';
    message.dataset.role = role;
    const author = document.createElement('p');
    author.className = 'assistant-message-author';
    author.textContent = title || (role === 'user' ? 'Вы' : 'Помощник');
    message.append(author);
    if (text) {
      const body = document.createElement('p');
      body.className = 'assistant-message-text';
      body.textContent = text;
      message.append(body);
    }
    history.append(message);
    return message;
  }

  function setBusy(value) {
    busy = value;
    submit.disabled = clear.disabled = busy || !chatId;
    newChat.disabled = busy;
    chatList.querySelectorAll('button').forEach(button => { button.disabled = busy; });
  }

  function renderChats() {
    chatList.replaceChildren();
    chatTitle.textContent = 'Работа с данными ФинПлана';
    for (const chat of chats) {
      const item = document.createElement('li');
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'assistant-chat-select';
      button.textContent = button.title = chat.title || 'Новый чат';
      button.disabled = busy;
      if (chat.id === chatId) {
        button.setAttribute('aria-current', 'true');
        chatTitle.textContent = button.textContent;
      }
      button.onclick = () => { if (chat.id !== chatId) selectChat(chat.id); };
      item.append(button, chatAction(chat, false), chatAction(chat, true));
      chatList.append(item);
    }
  }

  function setChatStatus(message, error = false) {
    chatStatus.textContent = message;
    chatStatus.classList.toggle('error', error);
  }

  function chatAction(chat, deleting) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = deleting ? 'assistant-chat-action assistant-chat-delete' : 'assistant-chat-action';
    button.title = deleting ? 'Удалить чат' : 'Переименовать чат';
    button.setAttribute('aria-label', `${button.title} «${chat.title || 'Новый чат'}»`);
    button.textContent = deleting ? '×' : '✎';
    button.disabled = busy;
    button.onclick = () => editChat(chat, deleting);
    return button;
  }

  function editChat(chat, deleting) {
    if (busy) return;
    setChatStatus('');
    $('assistant-chat-dialog-title').textContent = deleting ? 'Удалить чат?' : 'Переименовать чат';
    $('assistant-chat-name-field').hidden = chatName.disabled = deleting;
    chatName.value = (chat.title || '').slice(0, chatName.maxLength).replace(/[\uD800-\uDBFF]$/, '');
    chatName.setCustomValidity('');
    const note = $('assistant-chat-delete-note');
    note.hidden = !deleting;
    note.textContent = deleting ? `История чата «${chat.title || 'Новый чат'}» будет удалена.` : '';
    $('assistant-chat-apply').textContent = deleting ? 'Удалить' : 'Сохранить';
    $('assistant-chat-dialog-form').onsubmit = event => {
      event.preventDefault();
      const title = chatName.value.trim();
      if (!deleting && !title) {
        chatName.setCustomValidity('Введите название чата.');
        chatName.reportValidity();
        return;
      }
      chatDialog.close();
      return changeChat(chat.id, deleting ? undefined : title);
    };
    chatDialog.showModal();
    if (deleting) chatCancel.focus();
    else chatName.select();
  }

  async function changeChat(id, title) {
    const deleting = title === undefined;
    setBusy(true);
    try {
      const method = deleting ? 'DELETE' : 'PATCH';
      const data = await chatRequest(`${chatsPath}/${encodeURIComponent(id)}`, method, deleting ? undefined : { title });
      chats = data.chats;
      if (chats.some(chat => chat.id === chatId)) {
        renderChats();
      } else {
        setStatus('');
        displayChat({ chats, turns: [], chatId: undefined });
        displayChat(await chatRequest(`${chatsPath}?chatId=${encodeURIComponent(chats[0].id)}`));
      }
      setChatStatus(deleting ? 'Чат удалён.' : 'Чат переименован.');
    } catch (error) {
      setChatStatus(error.message, true);
    } finally {
      setBusy(false);
      (chatList.children[chats.findIndex(chat => chat.id === id)]?.firstElementChild
        || chatList.querySelector('[aria-current]') || newChat).focus({ preventScroll: true });
    }
  }

  function displayChat(data) {
    ({ chats, turns, chatId } = data);
    const url = new URL(location.href);
    if (chatId) url.searchParams.set('chat', chatId);
    else url.searchParams.delete('chat');
    window.history.replaceState(window.history.state, '', url);
    question.value = '';
    resetAnswer();
    renderChats();
    renderHistory();
    const lastJob = turns.findLast(turn => turn.jobId);
    if (lastJob) watchJob(lastJob.jobId);
  }

  async function selectChat(id, create = false, focus = true) {
    if (busy) return;
    setBusy(true);
    setStatus(create ? 'Создаю чат…' : 'Загружаю чат…');
    try {
      const path = id ? `${chatsPath}?chatId=${encodeURIComponent(id)}` : chatsPath;
      displayChat(await chatRequest(path, create ? 'POST' : 'GET'));
      setStatus('');
      if (focus) question.focus({ preventScroll: true });
    } catch (error) {
      setStatus(error.message, true);
    } finally {
      setBusy(false);
    }
  }

  function resetAnswer() {
    activeTurn = watchedJob = undefined;
    result.hidden = planBox.hidden = jobBox.hidden = true;
  }

  function watchJob(id) {
    const watch = Symbol();
    watchedJob = watch;
    jobBox.hidden = false;
    jobOpen.hidden = true;
    jobStatus.textContent = `Задание запущено. Номер задания ${id}.`;
    async function poll() {
      if (watchedJob !== watch) return;
      try {
        const response = await fetch('/api/jobs/' + encodeURIComponent(id), { cache: 'no-store' });
        if (watchedJob !== watch) return;
        if (!response.ok) {
          jobStatus.textContent = `Не удалось проверить задание. Номер задания ${id}.`;
          return;
        }
        const job = await response.json();
        if (watchedJob !== watch) return;
        const labels = { queued: 'В очереди', running: 'Выполняется', succeeded: 'Готово', cancelled: 'Отменено', failed: 'Ошибка' };
        const message = job.error || job.message || labels[job.state] || 'Состояние неизвестно';
        jobStatus.textContent = `${message} Номер задания ${id}.`;
        if (job.state === 'queued' || job.state === 'running') {
          setTimeout(poll, 1000);
          return;
        }
        const url = localUrl(job.result?.url);
        const resultUrl = url && /^\/datasets\/(?:initial|[a-f0-9]{32})\/calendar_view\.html$/.test(url.pathname);
        if (job.state === 'succeeded' && (job.result?.preview || resultUrl)) {
          jobOpen.textContent = job.result?.preview ? 'Проверить документы' : 'Открыть результат';
          jobOpen.hidden = false;
          jobOpen.onclick = async () => {
            try {
              if (job.result?.preview) await follow({ page: 'reader', jobId: id });
              else location.assign(url.href);
            } catch (error) {
              jobStatus.textContent = error.message;
            }
          };
        }
      } catch {
        if (watchedJob !== watch) return;
        jobStatus.textContent = `Связь с сервером прервалась. Проверка возобновится автоматически. Номер задания ${id}.`;
        setTimeout(poll, 3000);
      }
    }
    poll();
  }

  function applyPayment(payment) {
    if (payment.operation === 'register') {
      const update = Finance.registerPayment(BASE, edits, D.cutoff, payment.obligationId,
        payment.amount, payment.date, D.forecast_end);
      edits = update.edits;
      D = update.data;
    } else if (payment.operation === 'revert') {
      const updated = edits.filter(t => t.id !== payment.paymentId);
      if (updated.length === edits.length) throw Error('Демонстрационная оплата уже отменена.');
      D = Finance.calculate(BASE, updated, D.cutoff, D.forecast_end);
      edits = updated;
    } else {
      throw Error('Действие с оплатой не поддерживается.');
    }
    refresh();
  }

  function showAnswer(data, request, stale, turn) {
    const answer = data.title ? data : legacyAnswer(data, request);
    const amounts = $('assistant-amounts');
    const period = $('assistant-period'), minimum = $('assistant-minimum');
    $('assistant-title').textContent = answer.title;
    const explanation = $('assistant-explanation');
    explanation.textContent = answer.explanation || '';
    explanation.hidden = !answer.explanation;
    period.textContent = answer.period || '';
    period.hidden = !answer.period;
    minimum.textContent = answer.minimum || '';
    minimum.hidden = !answer.minimum;
    amounts.hidden = !answer.metrics?.length;
    amounts.innerHTML = (answer.metrics || []).map(metric => `<div class="card"><dt class="muted">${esc(metric.label)}</dt>
      <dd${metric.id ? ` id="${esc(metric.id)}"` : ''} class="value${metric.negative ? ' negative' : ''}">${esc(metric.value)}</dd></div>`).join('');

    async function move(nav, obligationId) {
      if (stale()) return;
      try { await follow(nav, obligationId); }
      catch (error) { setStatus(error.message, true); }
    }
    drawTable($('assistant-table'), answer.table, id => move({ page: 'obligations', currency: answer.navigation?.currency }, id));
    open.hidden = !answer.navigation;
    open.textContent = answer.navigation?.page === 'obligations' ? 'Открыть обязательства' : 'Открыть раздел';
    open.onclick = () => move(answer.navigation);
    const exportBox = $('assistant-export');
    exportBox.replaceChildren();
    exportBox.hidden = !turn.export;
    if (turn.export) exportBox.append(downloadButton(turn));

    const plan = answer.plan;
    planBox.hidden = !plan;
    if (plan) {
      $('assistant-plan-title').textContent = plan.title;
      $('assistant-plan-description').textContent = plan.description;
      $('assistant-plan-details').innerHTML = (plan.details || []).map(item =>
        `<li><strong>${esc(item.label)}</strong> ${esc(item.value)}</li>`).join('');
      dismiss.onclick = () => {
        planBox.hidden = true;
        setStatus('Действие отклонено.');
      };
      confirm.onclick = async () => {
        if (planBox.hidden || confirm.disabled || submit.disabled || stale()) return;
        confirm.disabled = dismiss.disabled = true;
        setBusy(true);
        setStatus('Подтверждаю действие…');
        try {
          const response = await post('/api/assistant/confirm', {
            planId: plan.id, chatId: request.chatId, datasetId, cutoff: request.cutoff, forecastEnd: request.forecastEnd,
            currency: request.currency, edits: request.edits
          });
          const turn = turns.find(turn => turn.id === activeTurn);
          if (turn) turn.outcome = response.message;
          if (response.jobId) watchJob(response.jobId);
          if (response.payment) {
            if (stale()) return;
            applyPayment(response.payment);
          }
          planBox.hidden = true;
          setStatus(response.message || 'Действие подтверждено.');
        } catch (error) {
          setStatus(error.message, true);
        } finally {
          confirm.disabled = dismiss.disabled = false;
          setBusy(false);
        }
      };
    }
    result.hidden = false;
  }

  form.hidden = false;
  sidebar.hidden = false;
  chatCancel.onclick = () => chatDialog.close();
  chatName.oninput = () => chatName.setCustomValidity('');
  newChat.onclick = () => selectChat(undefined, true);
  selectChat(new URLSearchParams(location.search).get('chat'), false, false);

  clear.onclick = async () => {
    if (clear.disabled || !window.confirm('Очистить историю этого чата?')) return;
    setBusy(true);
    try {
      const data = await chatRequest(`${chatsPath}/${encodeURIComponent(chatId)}/history`, 'DELETE');
      turns = data.turns;
      resetAnswer();
      renderHistory();
      setStatus('История очищена.');
      question.focus();
    } catch (error) {
      setStatus(error.message, true);
    } finally {
      setBusy(false);
    }
  };

  form.onsubmit = async event => {
    event.preventDefault();
    if (submit.disabled) return;
    const text = question.value.trim();
    if (!text) return setStatus('Введите вопрос.', true);
    result.hidden = true;
    activeTurn = undefined;

    const request = { chatId, datasetId, question: text, cutoff: D.cutoff, forecastEnd: D.forecast_end, currency: mode, edits };
    const stale = () => {
      if (request.cutoff === D.cutoff && request.forecastEnd === D.forecast_end && request.edits === edits) return false;
      result.hidden = true;
      setStatus('Прогноз изменился. Задайте вопрос ещё раз.', true);
      return true;
    };
    setBusy(true);
    renderHistory(text);
    setStatus('Готовлю ответ…');
    try {
      const data = await post('/api/assistant', request);
      turns = data.turns;
      chats = [{ id: chatId, title: data.title }, ...chats.filter(chat => chat.id !== chatId)];
      renderChats();
      if (question.value.trim() === text) question.value = '';
      if (stale()) return renderHistory();
      const turn = turns.at(-1);
      showAnswer(data.answer, request, stale, turn);
      activeTurn = turn.id;
      renderHistory();
      setStatus('');
    } catch (error) {
      renderHistory();
      setStatus(error.message || 'Помощник недоступен. Попробуйте ещё раз.', true);
    } finally {
      setBusy(false);
    }
  };
})();
