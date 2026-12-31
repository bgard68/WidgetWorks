import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { AdminWidgetsPage } from './AdminWidgetsPage'
import { renderWithProviders, signIn, stubFetch } from '../../test/render'

/**
 * Catalog administration. The delete path is the one that can destroy data, so what matters is
 * that nothing is sent before the confirmation, that cancelling sends nothing at all, and that a
 * Manager is never shown the control in the first place.
 */
describe('AdminWidgetsPage', () => {
  const widget = {
    id: 'w-1',
    sku: 'WW-001',
    name: 'Standard Widget',
    description: 'A dependable widget.',
    imageUrl: null,
    price: 12.5,
    quantityOnHand: 10,
    quantityReserved: 0,
    quantityAvailable: 10,
    isActive: true,
  }

  const catalog = () => ({ items: [widget], page: 1, pageSize: 100, total: 1 })

  it('lists the catalog it loads', async () => {
    signIn('Administrator')
    stubFetch([['/admin/catalog/widgets', catalog]])

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    expect(await screen.findByText('Standard Widget')).toBeInTheDocument()
    expect(screen.getByText('WW-001')).toBeInTheDocument()
  })

  it('asks before deleting, and sends nothing until confirmed', async () => {
    signIn('Administrator')
    const calls = stubFetch([['/admin/catalog/widgets', catalog]])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))

    // The dialog names the widget and explains the two outcomes before anything happens.
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/Delete this widget\?/)).toBeInTheDocument()
    expect(within(dialog).getByText(/archived/)).toBeInTheDocument()
    expect(calls.some((c) => c.init?.method === 'DELETE')).toBe(false)
  })

  it('cancelling closes the dialog without touching the API', async () => {
    signIn('Administrator')
    const calls = stubFetch([['/admin/catalog/widgets', catalog]])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByText('Delete this widget?')).not.toBeVisible())
    expect(calls.some((c) => c.init?.method === 'DELETE')).toBe(false)
    expect(screen.getByText('Standard Widget')).toBeInTheDocument()
  })

  it('confirming deletes and reports that it was removed outright', async () => {
    signIn('Administrator')
    const calls = stubFetch([
      ['/admin/catalog/widgets/w-1', () => ({ outcome: 'Deleted' })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))

    await waitFor(() => expect(screen.getByText(/was deleted/)).toBeInTheDocument())
    expect(screen.getByText(/no order history/)).toBeInTheDocument()

    const del = calls.find((c) => c.init?.method === 'DELETE')
    expect(del?.url).toContain('/admin/catalog/widgets/w-1')
  })

  it('reports an archive differently from a delete, because the outcome differs', async () => {
    signIn('Administrator')
    stubFetch([
      ['/admin/catalog/widgets/w-1', () => ({ outcome: 'Archived', orderLineCount: 3 })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))

    // Staff need to know the widget still exists behind past orders, and on how many.
    await waitFor(() => expect(screen.getByText(/archived instead/)).toBeInTheDocument())
    expect(screen.getByText(/3 order lines/)).toBeInTheDocument()
  })

  it('does not offer delete to a manager', async () => {
    signIn('Manager')
    stubFetch([['/admin/catalog/widgets', catalog]])

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    expect(await screen.findByText('Standard Widget')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete Standard Widget' })).not.toBeInTheDocument()
  })

  it('shows the API error instead of failing silently', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ error: 'Catalog unavailable.' }),
      { status: 500, headers: { 'Content-Type': 'application/json' } },
    )))

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    expect(await screen.findByText(/Catalog unavailable/)).toBeInTheDocument()
  })

  it('adjusting stock posts the delta', async () => {
    signIn('Administrator')
    const calls = stubFetch([
      ['/inventory', () => ({ ...widget, quantityOnHand: 20, quantityAvailable: 20 })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Add 10 to Standard Widget' }))

    await waitFor(() => expect(calls.some((c) => c.url.includes('/inventory'))).toBe(true))
    const call = calls.find((c) => c.url.includes('/inventory'))
    expect(JSON.parse(String(call?.init?.body))).toMatchObject({ quantityOnHandDelta: 10 })
  })

  it('removing stock posts a negative delta', async () => {
    signIn('Administrator')
    const calls = stubFetch([
      ['/inventory', () => ({ ...widget, quantityOnHand: 0, quantityAvailable: 0 })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Remove 10 from Standard Widget' }))

    await waitFor(() => expect(calls.some((c) => c.url.includes('/inventory'))).toBe(true))
    const call = calls.find((c) => c.url.includes('/inventory'))
    expect(JSON.parse(String(call?.init?.body))).toMatchObject({ quantityOnHandDelta: -10 })
  })

  it('reports a refused stock adjustment', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'POST') {
        return new Response(JSON.stringify({ error: 'On-hand cannot drop below the reserved quantity.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Remove 10 from Standard Widget' }))

    expect(await screen.findByText(/cannot drop below the reserved/)).toBeInTheDocument()
  })

  // ---- sending a stock adjustment again -----------------------------------------------

  const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), {
    status, headers: { 'Content-Type': 'application/json' },
  })

  const lost = () => { throw new TypeError('Failed to fetch') }

  /** Answers each stock adjustment with the next of these, and records the key and amount it came with. */
  function stubAdjustments(...answers: Array<() => Response | Promise<Response>>) {
    const sent: Array<{ url: string; key: string | null; delta: number }> = []
    const second = { ...widget, id: 'w-2', sku: 'WW-002', name: 'Other Widget' }
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method !== 'POST') return json({ items: [widget, second], page: 1, pageSize: 100, total: 2 })
      sent.push({
        url: String(input),
        key: new Headers(init.headers).get('Idempotency-Key'),
        delta: JSON.parse(String(init.body)).quantityOnHandDelta,
      })
      return answers[sent.length - 1]()
    }))
    return sent
  }

  const add = () => screen.findByRole('button', { name: 'Add 10 to Standard Widget' })
  const remove = () => screen.findByRole('button', { name: 'Remove 10 from Standard Widget' })
  const settled = async () => waitFor(async () => expect(await add()).toHaveAttribute('aria-disabled', 'false'))

  it.each([
    ['a lost connection', lost],
    ['a server error', () => json({ error: 'Something went wrong.' }, 500)],
    ['a gateway timeout', () => new Response('', { status: 504 })],
  ])('after %s, says trying again is safe and reuses the key', async (_what, failure) => {
    signIn('Administrator')
    const sent = stubAdjustments(failure, () => json({ quantityAvailable: 20 }), () => json({ quantityAvailable: 30 }))
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    await user.click(await add())

    const note = await screen.findByText(/“Standard Widget” changed\. It is safe to press \+10 again/)
    expect(note).toHaveTextContent('the change will only be made once')
    expect(note.closest('[role="alert"]')).not.toBeNull()

    await settled()
    await user.click(await add())
    await waitFor(() => expect(sent).toHaveLength(2))
    expect(sent[0].key).toMatch(/^[0-9a-f-]{36}$/)
    expect(sent[1]).toEqual(sent[0])

    // Settled now, so the note goes and the next press is a new change.
    await settled()
    expect(screen.queryByText(/It is safe to press/)).not.toBeInTheDocument()
    await user.click(await add())
    await waitFor(() => expect(sent).toHaveLength(3))
    expect(sent[2].key).not.toBe(sent[0].key)
  })

  it.each([
    [400, 'On-hand quantity cannot go negative.', undefined],
    [409, 'This Idempotency-Key was already used for a different request.', 'idempotency_key_reused'],
  ])('a %i refusal is final: no invitation to retry, and a new key next time', async (status, error, code) => {
    signIn('Administrator')
    const sent = stubAdjustments(() => json({ error, code }, status), () => json({ quantityAvailable: 0 }))
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    await user.click(await remove())
    expect(await screen.findByText(error)).toBeInTheDocument()
    expect(screen.queryByText(/It is safe to press/)).not.toBeInTheDocument()

    await settled()
    await user.click(await remove())
    await waitFor(() => expect(sent).toHaveLength(2))
    expect(sent[1].key).not.toBe(sent[0].key)
  })

  it('a request that was turned away changed nothing, so the next press is a new change', async () => {
    signIn('Administrator')
    const sent = stubAdjustments(() => json({ error: 'Too many requests.' }, 429), () => json({ quantityAvailable: 20 }))
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    await user.click(await add())
    expect(await screen.findByText('Too many requests.')).toBeInTheDocument()
    expect(screen.queryByText(/It is safe to press/)).not.toBeInTheDocument()

    await settled()
    await user.click(await add())
    await waitFor(() => expect(sent).toHaveLength(2))
    expect(sent[1].key).not.toBe(sent[0].key)
  })

  it('a retry that was turned away says nothing about the first try, so its key is kept', async () => {
    signIn('Administrator')
    const sent = stubAdjustments(lost, () => json({ error: 'Too many requests.' }, 429), () => json({ quantityAvailable: 20 }))
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    await user.click(await add())
    await screen.findByText(/safe to press \+10 again/)
    await settled()
    await user.click(await add())
    await screen.findByText('Too many requests.')
    expect(screen.getByText(/safe to press \+10 again/)).toBeInTheDocument()

    await settled()
    await user.click(await add())
    await waitFor(() => expect(sent).toHaveLength(3))
    expect(new Set(sent.map((s) => s.key)).size).toBe(1)
  })

  it('a different amount or widget is a different change, and does not lose the first key', async () => {
    signIn('Administrator')
    const sent = stubAdjustments(lost, lost, lost, () => json({ quantityAvailable: 20 }))
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    await user.click(await add())
    await screen.findByText(/safe to press \+10 again/)
    await settled()
    await user.click(await remove())
    await screen.findByText(/safe to press −10 again/)
    await settled()
    await user.click(await screen.findByRole('button', { name: 'Add 10 to Other Widget' }))
    await screen.findByText(/“Other Widget” changed/)
    // All three are still open, and pressing any of them again would repeat that change and no other.
    expect(screen.getAllByText(/It is safe to press/)).toHaveLength(3)
    await user.click(await add())
    await waitFor(() => expect(sent).toHaveLength(4))

    expect(sent.map((s) => s.delta)).toEqual([10, -10, 10, 10])
    expect(new Set(sent.slice(0, 3).map((s) => s.key)).size).toBe(3)
    expect(sent[3].key).toBe(sent[0].key)
    await waitFor(() => expect(screen.getAllByText(/It is safe to press/)).toHaveLength(2))
  })

  it('ignores presses while a change to that widget is on its way, without losing keyboard focus', async () => {
    signIn('Administrator')
    let answer: (response: Response) => void = () => {}
    const sent = stubAdjustments(
      () => new Promise<Response>((resolve) => { answer = resolve }),
      () => json({ quantityAvailable: 20 }),
    )
    const user = userEvent.setup()
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    ;(await add()).focus()
    await user.keyboard('{Enter}')
    await waitFor(async () => expect(await add()).toHaveAttribute('aria-disabled', 'true'))
    expect(await remove()).toHaveAttribute('aria-disabled', 'true')
    expect(await add()).toHaveFocus()

    await user.keyboard('{Enter}')
    await user.click(await remove())
    expect(sent).toHaveLength(1)

    // Only that widget waits.
    const other = await screen.findByRole('button', { name: 'Add 10 to Other Widget' })
    expect(other).toHaveAttribute('aria-disabled', 'false')
    await user.click(other)
    await waitFor(() => expect(sent).toHaveLength(2))
    expect(await add()).toHaveAttribute('aria-disabled', 'true')

    answer(json({ quantityAvailable: 20 }))
    await settled()
  })

  // ---- create -------------------------------------------------------------------------

  async function fillNewWidget(user: ReturnType<typeof userEvent.setup>) {
    await user.type(screen.getByLabelText('SKU'), 'WW-006')
    await user.type(screen.getByLabelText('Name'), 'Turbo Widget')
    await user.type(screen.getByLabelText('Description'), 'Fast.')
    await user.clear(screen.getByLabelText('Price'))
    await user.type(screen.getByLabelText('Price'), '19.99')
    await user.clear(screen.getByLabelText('Qty on hand'))
    await user.type(screen.getByLabelText('Qty on hand'), '25')
    await user.click(screen.getByRole('button', { name: 'Add widget' }))
  }

  it('creates a widget from the form, sending numbers as numbers', async () => {
    signIn('Administrator')
    const calls = stubFetch([['/admin/catalog/widgets', catalog]])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await screen.findByText('Standard Widget')
    await fillNewWidget(user)

    await waitFor(() => expect(calls.some((c) => c.init?.method === 'POST')).toBe(true))
    const post = calls.find((c) => c.init?.method === 'POST')
    // Price and quantity are typed into text inputs; the API needs numbers, not strings.
    expect(JSON.parse(String(post?.init?.body))).toEqual({
      sku: 'WW-006',
      name: 'Turbo Widget',
      description: 'Fast.',
      imageUrl: null,
      price: 19.99,
      quantityOnHand: 25,
    })

    // The form empties itself, ready for the next one.
    await waitFor(() => expect(screen.getByLabelText('SKU')).toHaveValue(''))
  })

  it('keeps what was typed when the create is rejected', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'POST') {
        return new Response(JSON.stringify({ error: 'A widget with that SKU already exists.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await screen.findByText('Standard Widget')
    await fillNewWidget(user)

    expect(await screen.findByText(/SKU already exists/)).toBeInTheDocument()
    // Re-typing everything after a duplicate SKU would be its own small cruelty.
    expect(screen.getByLabelText('SKU')).toHaveValue('WW-006')
  })

  // ---- visibility ---------------------------------------------------------------------

  it.each([
    ['Live', true, false],
    ['Hidden', false, true],
  ])('toggling a %s widget sends the inverted flag and nothing else about it', async (button, isActive, sent) => {
    signIn('Administrator')
    const calls = stubFetch([[
      '/admin/catalog/widgets', () => ({ items: [{ ...widget, isActive }], page: 1, pageSize: 100, total: 1 }),
    ]])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: button }))

    await waitFor(() => expect(calls.some((c) => c.init?.method === 'PUT')).toBe(true))
    const puts = calls.filter((c) => c.init?.method === 'PUT')
    expect(puts).toHaveLength(1)
    expect(puts[0].url).toMatch(/\/admin\/catalog\/widgets\/w-1\/visibility$/)
    // The price and name here are as old as the page. Sent along, they would undo a colleague's edit.
    expect(JSON.parse(String(puts[0].init?.body))).toEqual({ isActive: sent })
  })

  it('shows a hidden widget as hidden', async () => {
    signIn('Administrator')
    stubFetch([['/admin/catalog/widgets', () => ({ items: [{ ...widget, isActive: false }], page: 1, pageSize: 100, total: 1 })]])

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })

    expect(await screen.findByRole('button', { name: 'Hidden' })).toHaveClass('pill-err')
  })

  it('reports a failed visibility toggle', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'PUT') {
        return new Response(JSON.stringify({ error: 'Widget is archived and can no longer be edited.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Live' }))

    expect(await screen.findByText(/archived and can no longer be edited/)).toBeInTheDocument()
  })

  // ---- delete failure + notice --------------------------------------------------------

  it('reports a failed delete and closes the dialog rather than leaving it stuck', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'DELETE') {
        return new Response(JSON.stringify({ error: 'Widget not found.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))

    expect(await screen.findByText('Widget not found.')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText('Delete this widget?')).not.toBeVisible())
  })

  it('the outcome notice can be dismissed', async () => {
    signIn('Administrator')
    stubFetch([
      ['/admin/catalog/widgets/w-1', () => ({ outcome: 'Deleted' })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))
    await screen.findByText(/was deleted/)

    await user.click(screen.getByRole('button', { name: 'Dismiss' }))

    expect(screen.queryByText(/was deleted/)).not.toBeInTheDocument()
  })

  it('reports a single order line in the singular', async () => {
    signIn('Administrator')
    stubFetch([
      ['/admin/catalog/widgets/w-1', () => ({ outcome: 'Archived', orderLineCount: 1 })],
      ['/admin/catalog/widgets', catalog],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))

    expect(await screen.findByText(/1 order line,/)).toBeInTheDocument()
  })

  it.each([
    ['create', 'Add widget', 'Create failed.'],
    ['visibility toggle', 'Live', 'Update failed.'],
    ['stock adjustment', 'Add 10 to Standard Widget', 'Stock adjustment failed.'],
  ])('falls back to its own message when the %s fails with a non-Error', async (_what, button, message) => {
    signIn('Administrator')
    let listed = false
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method && init.method !== 'GET') throw 'network exploded'
      listed = true
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await screen.findByText('Standard Widget')
    if (button === 'Add widget') {
      await user.type(screen.getByLabelText('SKU'), 'WW-006')
      await user.type(screen.getByLabelText('Name'), 'Turbo Widget')
    }
    await user.click(screen.getByRole('button', { name: button }))

    expect(await screen.findByText(message)).toBeInTheDocument()
    expect(listed).toBe(true)
  })

  it('falls back to its own message when a delete fails with a non-Error', async () => {
    signIn('Administrator')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'DELETE') throw 'network exploded'
      return new Response(JSON.stringify(catalog()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    await user.click(await screen.findByRole('button', { name: 'Delete Standard Widget' }))
    await user.click(await screen.findByRole('button', { name: 'Delete widget' }))

    expect(await screen.findByText('Delete failed.')).toBeInTheDocument()
  })

  it('tells an administrator that removal is available, and a manager that it is not', async () => {
    signIn('Administrator')
    stubFetch([['/admin/catalog/widgets', catalog]])
    const { unmount } = renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    expect(await screen.findByText(/or remove it entirely/)).toBeInTheDocument()
    // The API refuses the original widgets, so the page must not offer to remove just anything.
    expect(screen.getByText(/or remove it entirely/)).toHaveTextContent(/if a person added it.*original widgets stay/i)
    unmount()

    localStorage.clear()
    signIn('Manager')
    stubFetch([['/admin/catalog/widgets', catalog]])
    renderWithProviders(<AdminWidgetsPage />, { at: '/admin/widgets' })
    expect(await screen.findByText(/hide a product from the storefront\./)).toBeInTheDocument()
  })
})
