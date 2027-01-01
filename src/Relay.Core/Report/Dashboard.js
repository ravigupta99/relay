(() => {
  'use strict'

  const $ = id => document.getElementById(id)
  const text = (id, value) => {
    $(id).textContent = value
  }
  const lower = value => String(value ?? '').toLowerCase()
  const unitLabel = unit => unit === 'ai_credits' ? 'AIC' : unit
  const shared = Symbol('Shared')
  const unattributed = Symbol('Unattributed')
  const number = value => Number.isFinite(Number(value)) ? Number(value) : 0
  const colors = {
    plan: '#5873cf',
    implement: '#008978',
    review: '#8665bb',
    retry: '#dc872c',
    other: '#718792'
  }
  const axis = {
    axisLabel: { color: '#526775', fontSize: 11 },
    axisTick: { show: false },
    axisLine: { show: false }
  }
  const tooltip = {
    trigger: 'item',
    confine: true,
    renderMode: 'richText',
    backgroundColor: '#142f39',
    borderWidth: 0,
    textStyle: { color: '#fff', fontSize: 12 }
  }

  let snapshot = parse($('snapshot').textContent)
  const offline = snapshot !== null
  let connected = false
  let final = false
  let frozenAt = 0
  let filter = 'all'
  let measure = 'cost'
  let focusTarget = null
  let selected = null
  let costUnit = null
  let targetNames = new Map()
  let timeline
  let usage
  let source
  const rows = new Map()

  function parse(value) {
    try {
      return JSON.parse(value)
    } catch {
      return null
    }
  }

  function unitKey(unit) {
    return `${unit.label}\0${unit.attempt}`
  }

  function refreshTargetNames() {
    targetNames = new Map((snapshot?.targets || []).map(target => [lower(target.id), target.id]))
  }

  function laneKey(unit) {
    return unit.target == null ? shared : targetNames.get(lower(unit.target)) ?? unattributed
  }

  function laneLabel(key) {
    if (key === shared || key === unattributed) {
      return key.description
    }
    return ['shared', 'unattributed'].includes(lower(key)) ? `${key} (target)` : key
  }

  function statusClass(value) {
    return lower(value).replace(/[^a-z]/g, '')
  }

  function time(value) {
    if (!value) {
      return '—'
    }

    const date = new Date(value)
    return Number.isNaN(date.valueOf()) ? '—' : `${date.toISOString().slice(11, 19)} UTC`
  }

  function duration(milliseconds) {
    const seconds = Math.max(0, Math.round(milliseconds / 1000))
    if (seconds < 60) {
      return `${seconds} sec`
    }

    const minutes = Math.floor(seconds / 60)
    const rest = seconds % 60
    return rest ? `${minutes} min ${rest} sec` : `${minutes} min`
  }

  function amount(value) {
    return number(value).toLocaleString(undefined, { maximumFractionDigits: 2 })
  }

  function displayNow() {
    if (connected && !final) {
      return Date.now()
    }

    return frozenAt || Date.parse(snapshot?.at) || Date.now()
  }

  function unitDuration(unit, now = displayNow()) {
    if (!unit.running) {
      return number(unit.agentMilliseconds)
    }

    const started = Date.parse(unit.startedAt)
    return Number.isNaN(started) ? 0 : Math.max(0, now - started)
  }

  function visibleUnits() {
    let units = snapshot?.units || []
    if (filter === 'retries') {
      units = units.filter(unit => number(unit.attempt) > 1)
    }
    if (focusTarget) {
      units = units.filter(unit => lower(unit.target) === lower(focusTarget))
    }
    return units
  }

  function callColor(unit) {
    if (number(unit.attempt) > 1) {
      return colors.retry
    }

    const action = lower(unit.label).split(':', 1)[0]
    return colors[action] || colors.other
  }

  function append(parent, tag, value, className) {
    const element = document.createElement(tag)
    if (className) {
      element.className = className
    }
    if (value != null) {
      element.textContent = value
    }
    parent.appendChild(element)
    return element
  }

  function setConnection(label, state) {
    text('connection', label)
    $('connection').className = `connection ${state || ''}`
  }

  function setPressed(container, attribute, value) {
    $(container).querySelectorAll(`button[${attribute}]`).forEach(button => {
      button.setAttribute('aria-pressed', String(button.getAttribute(attribute) === value))
    })
  }

  function syncCostUnits() {
    const units = new Set(Object.keys(snapshot.cost || {}))
    for (const unit of snapshot.units || []) {
      if (unit.costUnit) {
        units.add(unit.costUnit)
      }
    }
    if (snapshot.maxCost?.unit) {
      units.add(snapshot.maxCost.unit)
    }

    const available = [...units].sort((left, right) => left.localeCompare(right))
    if (!available.includes(costUnit)) {
      costUnit = available.includes(snapshot.maxCost?.unit) ? snapshot.maxCost.unit : available[0] || null
    }

    const select = $('costUnit')
    select.replaceChildren()
    for (const unit of available) {
      const option = append(select, 'option', unitLabel(unit))
      option.value = unit
    }
    select.value = costUnit || ''
    select.hidden = measure !== 'cost' || available.length <= 1
  }

  function renderHeader() {
    document.title = `Relay · ${snapshot.title || 'Run report'}`
    text('title', snapshot.title || 'Untitled run')
    text('meta', snapshot.stage ? `Stage / ${snapshot.stage}` : 'Run report')

    const targetCount = (snapshot.targets || []).length
    const questionCount = (snapshot.questions || []).length
    const stale = !connected && !final && !offline ? ' · stale' : ''
    text(
      'subtitle',
      `${targetCount} target${targetCount === 1 ? '' : 's'} · Updated ${time(snapshot.at)}${stale} · ${questionCount} open question${questionCount === 1 ? '' : 's'}`
    )

    text('status', snapshot.status || 'Unknown')
    $('status').className = `pill ${statusClass(snapshot.status)}`
    text('reportMode', `Apache ECharts · ${offline ? 'Offline snapshot' : final ? 'Final live snapshot' : 'Live dashboard'}`)
  }

  function renderQuestions() {
    const container = $('questions')
    container.replaceChildren()

    for (const question of snapshot.questions || []) {
      const card = append(container, 'section', null, 'callout')
      append(card, 'span', question.id || 'Question', 'question-id')
      const body = append(card, 'div', null, 'question-body')
      append(body, 'strong', question.text || '')
      append(
        body,
        'p',
        question.target
          ? `Target ${question.target}. Answer in the terminal or questions.md, then resume the run.`
          : 'Answer in the terminal or questions.md, then resume the run.'
      )

      if (question.target) {
        const button = append(card, 'button', `Show ${question.target} activity`)
        button.type = 'button'
        button.addEventListener('click', () => {
          focusTarget = question.target
          filter = 'all'
          updateControls()
          selectVisible(false)
          renderTimeline()
          $('activity').scrollIntoView({ behavior: 'smooth', block: 'center' })
        })
      }
    }
  }

  function renderMetrics() {
    const now = displayNow()
    const snapshotAt = Date.parse(snapshot.at)
    const elapsedGrowth = (connected || frozenAt) &&
      !final &&
      lower(snapshot.status) === 'running' &&
      !Number.isNaN(snapshotAt)
      ? Math.max(0, now - snapshotAt)
      : 0
    const elapsed = number(snapshot.elapsedMs) + elapsedGrowth
    const running = (snapshot.units || [])
      .filter(unit => unit.running)
      .reduce((total, unit) => total + unitDuration(unit, now), 0)
    const agent = number(snapshot.agentMs) + running

    text('elapsed', duration(elapsed))
    text('elapsedNote', 'Active run time')
    text('agentTime', duration(agent))

    const agentMinutes = agent / 60000
    if (snapshot.maxAgentMinutes == null) {
      text('agentNote', 'Includes parallel work')
    } else if (agentMinutes > snapshot.maxAgentMinutes) {
      text('agentNote', `${amount(agentMinutes - snapshot.maxAgentMinutes)} min over budget`)
    } else {
      text('agentNote', `${amount(agentMinutes)} of ${amount(snapshot.maxAgentMinutes)} min`)
    }

    const costs = Object.entries(snapshot.cost || {}).sort(([left], [right]) => left.localeCompare(right))
    text('costTotal', costs.length ? costs.map(([unit, value]) => `${amount(value)} ${unitLabel(unit)}`).join(' · ') : '—')

    let costNote = 'No cost recorded'
    if (snapshot.maxCost) {
      const spent = number((snapshot.cost || {})[snapshot.maxCost.unit])
      const limit = number(snapshot.maxCost.amount)
      const label = unitLabel(snapshot.maxCost.unit)
      costNote = spent > limit
        ? `${amount(spent - limit)} ${label} over budget`
        : `${amount(Math.max(0, limit - spent))} ${label} remaining`
    } else if (costs.length) {
      costNote = 'No cost budget configured'
    }
    text('costNote', costNote)

    const units = snapshot.units || []
    const repeats = units.filter(unit => number(unit.attempt) > 1).length
    text('callCount', String(units.length))
    text(
      'repeatCount',
      `${amount(snapshot.inputTokens)} in / ${amount(snapshot.outputTokens)} out · ${repeats ? `${repeats} repeat attempt${repeats === 1 ? '' : 's'}` : 'no repeat attempts'}`
    )
  }

  function renderTargets() {
    const container = $('targetList')
    container.replaceChildren()
    const targets = snapshot.targets || []
    $('emptyTargets').hidden = targets.length > 0

    for (const target of targets) {
      const card = append(container, 'article', null, `target ${statusClass(target.status)}`)
      append(card, 'strong', target.id)

      const details = [target.status]
      if (target.note) {
        details.push(target.note)
      }
      if (target.pullRequest) {
        details.push(
          target.pullRequestState
            ? `${target.pullRequest} (${target.pullRequestState})`
            : target.pullRequest
        )
      }
      append(card, 'p', details.filter(Boolean).join(' · '))

      const dependencies = (target.dependsOn || []).map(id => targetNames.get(lower(id)) || id)
      append(
        card,
        'p',
        dependencies.length ? `${dependencies.join(', ')} → ${target.id}` : 'Independent',
        'dependency'
      )
    }
  }

  function ensureCharts() {
    if (!window.echarts) {
      return false
    }

    if (!timeline) {
      timeline = window.echarts.init($('timeline'), null, { renderer: 'svg' })
      timeline.on('click', event => {
        if (event.data?.key) {
          selected = event.data.key
          renderSelection()
        }
      })
    }
    if (!usage) {
      usage = window.echarts.init($('usage'), null, { renderer: 'svg' })
    }
    return true
  }

  function timelineOption(units, now) {
    const keys = [...new Set(units.map(laneKey))]
    const lanes = keys.map(laneLabel)
    const calls = units.map(unit => {
      const parsedStart = Date.parse(unit.startedAt)
      const start = Number.isNaN(parsedStart) ? Date.parse(snapshot.at) : parsedStart
      return {
        unit,
        start,
        end: start + unitDuration(unit, now)
      }
    })
    const endpoints = calls.flatMap(call => [call.start, call.end]).filter(Number.isFinite)
    let min = Math.min(...endpoints)
    let max = Math.max(...endpoints)
    if (!Number.isFinite(min)) {
      min = Date.parse(snapshot.at) || Date.now()
      max = min + 1000
    }
    if (max <= min) {
      max = min + 1000
    }
    const padding = Math.max(1000, (max - min) * .04)
    const showDate = new Date(min).toISOString().slice(0, 10) !== new Date(max).toISOString().slice(0, 10)
    const showSeconds = max - min < 10 * 60 * 1000

    return {
      animation: false,
      useUTC: true,
      grid: {
        left: Math.max(62, Math.min(130, Math.max(...lanes.map(value => value.length), 6) * 8)),
        top: 8,
        bottom: showDate ? 50 : 38,
        right: 22
      },
      tooltip: {
        ...tooltip,
        formatter: event => {
          const unit = event.data.unit
          return `${unit.label}\n${laneLabel(laneKey(unit))} · attempt ${unit.attempt}\n${time(unit.startedAt)} · ${duration(unitDuration(unit, now))}\n${amount(unit.cost)} ${unitLabel(unit.costUnit) || 'cost'}`
        }
      },
      xAxis: {
        ...axis,
        type: 'time',
        minInterval: showSeconds ? 1000 : 60000,
        min: min - padding,
        max: max + padding,
        axisLabel: {
          ...axis.axisLabel,
          hideOverlap: true,
          formatter: value => {
            const utc = new Date(value).toISOString()
            return (showDate ? utc.slice(0, 10) + '\n' : '') + utc.slice(11, showSeconds ? 19 : 16)
          }
        },
        splitLine: {
          show: true,
          lineStyle: { color: '#e2eaec', type: 'dashed' }
        }
      },
      yAxis: {
        ...axis,
        type: 'category',
        inverse: true,
        data: lanes
      },
      series: [{
        type: 'custom',
        encode: { x: [1, 2], y: 0 },
        data: calls.map(call => ({
          key: unitKey(call.unit),
          unit: call.unit,
          value: [keys.indexOf(laneKey(call.unit)), call.start, call.end]
        })),
        renderItem: (params, api) => {
          const start = api.coord([api.value(1), api.value(0)])
          const end = api.coord([api.value(2), api.value(0)])
          const height = Math.min(20, api.size([0, 1])[1] * .55)
          const unit = calls[params.dataIndex].unit
          const chosen = unitKey(unit) === selected
          return {
            type: 'rect',
            shape: {
              x: start[0],
              y: start[1] - height / 2,
              width: Math.max(3, end[0] - start[0]),
              height,
              r: 4
            },
            style: {
              fill: callColor(unit),
              stroke: chosen ? '#142f39' : 'transparent',
              lineWidth: chosen ? 2 : 0
            }
          }
        }
      }]
    }
  }

  function renderTimeline() {
    const units = visibleUnits()
    const available = ensureCharts()
    $('timeline').hidden = !available
    $('timelineFallback').hidden = available
    if (!available) {
      return
    }
    if (!units.length) {
      timeline.clear()
      text('callDetail', 'No calls match this filter.')
      return
    }

    timeline.setOption(timelineOption(units, displayNow()), true)
    $('timeline').setAttribute(
      'aria-label',
      `${units.length} agent call${units.length === 1 ? '' : 's'} grouped by target`
    )
  }

  function usageValues(now) {
    const values = new Map()
    for (const unit of snapshot.units || []) {
      const key = laneKey(unit)
      if (measure === 'minutes') {
        values.set(key, (values.get(key) || 0) + unitDuration(unit, now) / 60000)
      } else if (unit.costUnit === costUnit) {
        values.set(key, (values.get(key) || 0) + number(unit.cost))
      }
    }
    return [...values]
      .map(([key, value]) => ({ name: laneLabel(key), value }))
      .filter(item => item.value > 0)
      .sort((left, right) => right.value - left.value)
  }

  function renderUsage() {
    const available = ensureCharts()
    $('usage').hidden = !available
    $('usageFallback').hidden = available
    if (!available) {
      return
    }

    const values = usageValues(displayNow())
    const label = unitLabel(costUnit)
    if (!values.length) {
      usage.clear()
      text(
        'breakdown',
        measure === 'cost'
          ? `No ${label || 'cost'} usage has been recorded. Switch to minutes to compare agent time.`
          : 'No agent time has been recorded.'
      )
      return
    }

    const suffix = measure === 'minutes' ? ' min' : ` ${label}`
    usage.setOption({
      animation: false,
      grid: {
        left: Math.max(64, Math.min(150, Math.max(...values.map(item => item.name.length), 6) * 7)),
        right: 48,
        bottom: 8,
        top: 4
      },
      tooltip: {
        ...tooltip,
        formatter: event => `${event.name}\n${amount(event.value)}${suffix}`
      },
      xAxis: { type: 'value', show: false },
      yAxis: {
        ...axis,
        type: 'category',
        inverse: true,
        data: values.map(item => item.name)
      },
      series: [{
        type: 'bar',
        barWidth: 16,
        showBackground: true,
        backgroundStyle: { color: '#f0f4f4', borderRadius: 4 },
        itemStyle: {
          borderRadius: 4,
          color: params => params.dataIndex === 0 ? '#008978' : '#8bbdb6'
        },
        label: {
          show: true,
          position: 'right',
          color: '#172d37',
          fontWeight: 600,
          formatter: params => amount(params.value)
        },
        data: values.map(item => item.value)
      }]
    }, true)

    const total = values.reduce((sum, item) => sum + item.value, 0)
    const top = values[0]
    text(
      'breakdown',
      `${top.name} used ${amount(top.value)}${suffix} · ${Math.round(top.value / total * 100)}% of ${label && measure === 'cost' ? label : 'agent minutes'}`
    )
    $('usage').setAttribute(
      'aria-label',
      measure === 'minutes' ? 'Agent minutes by target' : `${label} cost by target`
    )
  }

  function renderTable() {
    const body = $('callRows')
    body.replaceChildren()
    rows.clear()

    for (const unit of snapshot.units || []) {
      const row = append(body, 'tr')
      const key = unitKey(unit)
      row.tabIndex = 0
      row.dataset.key = key

      for (const value of [unit.label, laneLabel(laneKey(unit)), String(unit.attempt), time(unit.startedAt)]) {
        append(row, 'td', value)
      }
      const durationCell = append(row, 'td', duration(unitDuration(unit)))
      append(row, 'td', `${amount(unit.inputTokens)} / ${amount(unit.outputTokens)}`)
      append(row, 'td', `${amount(unit.cost)} ${unitLabel(unit.costUnit) || ''}`.trim() || '—')
      append(
        row,
        'td',
        unit.running ? 'Running' : number(unit.agentMilliseconds) > 0 ? 'Complete' : 'Marker'
      )
      rows.set(key, { row, durationCell })

      const choose = () => {
        selected = key
        renderSelection()
      }
      row.addEventListener('click', choose)
      row.addEventListener('keydown', event => {
        if (event.key === 'Enter' || event.key === ' ') {
          event.preventDefault()
          choose()
        }
      })
    }
  }

  function updateTableTimes() {
    for (const unit of snapshot.units || []) {
      const cells = rows.get(unitKey(unit))
      if (cells) {
        cells.durationCell.textContent = duration(unitDuration(unit))
      }
    }
  }

  function selectVisible(redrawTimeline = true) {
    const units = visibleUnits()
    if (!units.some(unit => unitKey(unit) === selected)) {
      selected = units[0] ? unitKey(units[0]) : null
    }
    renderSelection(redrawTimeline)
  }

  function renderSelection(redrawTimeline = true) {
    const unit = (snapshot.units || []).find(item => unitKey(item) === selected)
    for (const [key, value] of rows) {
      value.row.classList.toggle('selected', key === selected)
    }

    if (!unit) {
      text(
        'callDetail',
        visibleUnits().length ? 'Select a call to inspect it.' : 'No calls match this filter.'
      )
      return
    }

    text(
      'callDetail',
      `${unit.label} · ${laneLabel(laneKey(unit))} · attempt ${unit.attempt} · ${time(unit.startedAt)} · ${duration(unitDuration(unit))} · ${amount(unit.inputTokens)} / ${amount(unit.outputTokens)} tokens · ${amount(unit.cost)} ${unitLabel(unit.costUnit) || 'cost'}`
    )
    if (redrawTimeline && timeline) {
      renderTimeline()
    }
  }

  function updateControls() {
    setPressed('filter', 'data-filter', filter)
    setPressed('measure', 'data-measure', measure)

    const target = $('targetFilter')
    target.hidden = !focusTarget
    target.textContent = focusTarget ? `Target: ${focusTarget} ×` : ''
    target.setAttribute('aria-pressed', String(Boolean(focusTarget)))
    $('costUnit').hidden = measure !== 'cost' || $('costUnit').children.length <= 1
  }

  function render() {
    if (!snapshot) {
      return
    }

    refreshTargetNames()
    syncCostUnits()
    renderHeader()
    renderQuestions()
    renderMetrics()
    renderTargets()
    renderTable()

    const hasUnits = (snapshot.units || []).length > 0
    $('emptyCalls').hidden = hasUnits
    $('charts').hidden = !hasUnits
    $('callTableSection').hidden = !hasUnits
    if (hasUnits) {
      selectVisible(false)
      renderTimeline()
      renderUsage()
    }
    updateControls()
  }

  function tick() {
    if (!snapshot || !connected || final) {
      return
    }

    renderMetrics()
    updateTableTimes()
    renderSelection(false)
    renderTimeline()
    if (measure === 'minutes') {
      renderUsage()
    }
  }

  function apply(event, isFinal) {
    const next = parse(event.data)
    if (!next) {
      return
    }

    snapshot = next
    final = isFinal
    frozenAt = isFinal ? Date.parse(snapshot.at) || Date.now() : 0
    if (isFinal) {
      connected = false
      source?.close()
      setConnection('Final snapshot', 'final')
    }
    render()
  }

  $('filter').addEventListener('click', event => {
    const value = event.target.getAttribute?.('data-filter')
    if (!value) {
      return
    }

    filter = value
    focusTarget = null
    updateControls()
    selectVisible(false)
    renderTimeline()
  })

  $('targetFilter').addEventListener('click', () => {
    focusTarget = null
    updateControls()
    selectVisible(false)
    renderTimeline()
  })

  $('measure').addEventListener('click', event => {
    const value = event.target.getAttribute?.('data-measure')
    if (!value) {
      return
    }

    measure = value
    syncCostUnits()
    updateControls()
    renderUsage()
  })

  $('costUnit').addEventListener('change', event => {
    costUnit = event.target.value
    renderUsage()
  })

  window.addEventListener('resize', () => {
    timeline?.resize()
    usage?.resize()
  })

  if ('ResizeObserver' in window) {
    new ResizeObserver(() => {
      timeline?.resize()
      usage?.resize()
    }).observe(document.querySelector('main'))
  }

  if (snapshot) {
    frozenAt = Date.parse(snapshot.at) || Date.now()
    final = true
    setConnection('Offline snapshot', 'final')
    render()
  } else {
    const fragment = new URLSearchParams(location.hash.slice(1))
    let key = fragment.get('key')
    try {
      if (key) {
        sessionStorage.setItem('relay-dashboard-key', key)
      } else {
        key = sessionStorage.getItem('relay-dashboard-key')
      }
    } catch {
      // The page still reports a missing key if storage is unavailable.
    }

    if (location.hash) {
      history.replaceState(null, '', location.pathname + location.search)
    }

    if (!key) {
      frozenAt = Date.now()
      setConnection('Missing access key', 'disconnected')
    } else {
      source = new EventSource('/events?key=' + encodeURIComponent(key))
      source.onopen = () => {
        connected = true
        frozenAt = 0
        setConnection('Live · connected', 'connected')
        if (snapshot) {
          renderHeader()
        }
      }
      source.onerror = () => {
        if (final) {
          return
        }
        if (connected) {
          frozenAt = Date.now()
        }
        connected = false
        setConnection('Live · reconnecting', 'disconnected')
        render()
      }
      source.addEventListener('snapshot', event => apply(event, false))
      source.addEventListener('final', event => apply(event, true))
    }
  }

  setInterval(tick, 1000)
})()
