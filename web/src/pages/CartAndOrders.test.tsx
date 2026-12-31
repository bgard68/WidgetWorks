import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { CartPage } from './CartPage'
import { CheckoutPage } from './CheckoutPage'
import { OrdersPage } from './OrdersPage'
import { AdminOrderPage } from './admin/AdminOrderPage'
import { renderWithProviders, signIn, stubFetch, useCartId } from '../test/render'

const line = {
  widgetId: 'w-1',
  sku: 'WW-001',
  name: 'Standard Widget',
  unitPrice: 10,
  quantity: 2,
  quantityAvailable: 5,
  lineSubtotal: 20,
}

const cart = { id: 'cart-1', userId: null, items: [line], subtotal: 20, itemCount: 2 }

describe('CartPage', () => {
  it('lists what is in the basket', async () => {
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => cart]])

    renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByText('Standard Widget')).toBeInTheDocument()
    expect(screen.getByText('$20.00')).toBeInTheDocument()
  })

  it('increasing a quantity sends the new absolute quantity, not a delta', async () => {
    useCartId('cart-1')
    const calls = stubFetch([['/cart/cart-1', () => cart]])
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart' })
    await user.click(await screen.findByRole('button', { name: 'Increase quantity of Standard Widget' }))

    await waitFor(() => {
      const put = calls.find((c) => c.init?.method === 'PUT')
      expect(JSON.parse(String(put?.init?.body))).toMatchObject({ quantity: 3 })
    })
  })

  it('decreasing a quantity sends one fewer', async () => {
    useCartId('cart-1')
    const calls = stubFetch([['/cart/cart-1', () => cart]])
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart' })
    await user.click(await screen.findByRole('button', { name: 'Decrease quantity of Standard Widget' }))

    await waitFor(() => {
      const put = calls.find((c) => c.init?.method === 'PUT')
      expect(JSON.parse(String(put?.init?.body))).toMatchObject({ quantity: 1 })
    })
  })

  it('removing a line calls DELETE for that widget', async () => {
    useCartId('cart-1')
    const calls = stubFetch([['/cart/cart-1', () => cart]])
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart' })
    await user.click(await screen.findByRole('button', { name: 'Remove' }))

    await waitFor(() => {
      const del = calls.find((c) => c.init?.method === 'DELETE')
      expect(del?.url).toContain('w-1')
    })
  })

  it('sends the shopper to checkout', async () => {
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => cart]])
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart', routes: { '/checkout': <h1>Secure checkout</h1> } })
    await user.click(await screen.findByRole('button', { name: /Proceed to checkout|Checkout/i }))

    expect(await screen.findByRole('heading', { name: 'Secure checkout' })).toBeInTheDocument()
  })

  it('offers a way back to the store when empty', async () => {
    stubFetch([['/cart/', () => ({ ...cart, items: [], itemCount: 0, subtotal: 0 })]])

    renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByText('Your cart is empty')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Start shopping' })).toHaveAttribute('href', '/store')
  })

  it.each([
    ['cart', <CartPage />],
    ['checkout', <CheckoutPage />],
  ])('does not call the basket empty when the %s page could not load it', async (_case, page) => {
    useCartId('cart-1')
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ error: 'Something went wrong on our side.' }), {
      status: 500, headers: { 'Content-Type': 'application/json' },
    })))
    const user = userEvent.setup()

    renderWithProviders(page, { at: '/here' })

    expect(await screen.findByText('Something went wrong on our side.')).toBeInTheDocument()
    expect(screen.queryByText(/cart is empty|nothing to check out/i)).not.toBeInTheDocument()

    stubFetch([['/checkout/quote', () => ({})], ['/cart/cart-1', () => cart]])
    await user.click(screen.getByRole('button', { name: 'Try again' }))
    expect(await screen.findByText(/Standard Widget/)).toBeInTheDocument()
  })

  it('shows why an update failed instead of silently ignoring it', async () => {
    useCartId('cart-1')
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'PUT') {
        return new Response(JSON.stringify({ error: 'This widget is out of stock.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify(cart), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart' })
    await user.click(await screen.findByRole('button', { name: 'Increase quantity of Standard Widget' }))

    expect(await screen.findByText('This widget is out of stock.')).toBeInTheDocument()
  })

  it('will not push a line past what is in stock', async () => {
    useCartId('cart-1')
    // Two in the basket, two available: there is nothing left to add.
    stubFetch([['/cart/cart-1', () => ({ ...cart, items: [{ ...line, quantityAvailable: 2 }] })]])

    renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByRole('button', { name: 'Increase quantity of Standard Widget' })).toBeDisabled()
  })

  it.each([
    [9, false],
    [10, true],
    // A cart filled before the limit existed: no further up, but still able to come down.
    [12, true],
  ])('stops adding at the ten the API allows per widget (%i in the basket)', async (quantity, stopped) => {
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => ({ ...cart, items: [{ ...line, quantity, quantityAvailable: 50 }] })]])

    renderWithProviders(<CartPage />, { at: '/cart' })

    const more = await screen.findByRole('button', { name: 'Increase quantity of Standard Widget' })
    expect(more.hasAttribute('disabled')).toBe(stopped)
    expect(screen.getByRole('button', { name: 'Decrease quantity of Standard Widget' })).toBeEnabled()
  })

  it('says how much more would earn free shipping, then that it is earned', async () => {
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => cart]])   // $20 subtotal, under the $75 threshold
    const { unmount } = renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByText(/more to qualify for free standard shipping/)).toBeInTheDocument()
    expect(screen.getByText('$55.00')).toBeInTheDocument()
    unmount()

    localStorage.clear()
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => ({ ...cart, subtotal: 90, items: [{ ...line, quantity: 9, lineSubtotal: 90 }], itemCount: 9 })]])
    renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByText(/qualifies for/)).toBeInTheDocument()
  })

  it('falls back to its own message when the failure is not an Error', async () => {
    useCartId('cart-1')
    const first = { ...cart }
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'PUT') throw 'network exploded'
      calls++
      return new Response(JSON.stringify(first), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<CartPage />, { at: '/cart' })
    await user.click(await screen.findByRole('button', { name: 'Increase quantity of Standard Widget' }))

    expect(await screen.findByText('Could not update the cart.')).toBeInTheDocument()
    expect(calls).toBeGreaterThan(0)
  })

  it('counts a single item in the singular', async () => {
    useCartId('cart-1')
    stubFetch([['/cart/cart-1', () => ({ ...cart, itemCount: 1, subtotal: 10, items: [{ ...line, quantity: 1, lineSubtotal: 10 }] })]])

    renderWithProviders(<CartPage />, { at: '/cart' })

    expect(await screen.findByText('1 item')).toBeInTheDocument()
  })
})

describe('OrdersPage', () => {
  const order = {
    id: 'o-1',
    orderNumber: 'WW-20260501-ABC123',
    status: 'Paid',
    total: 29.19,
    itemCount: 2,
    createdAt: '2026-05-01T08:00:00Z',
  }

  it('lists the account orders with their status', async () => {
    signIn('Customer')
    stubFetch([['/orders', () => [order]]])

    renderWithProviders(<OrdersPage />, { at: '/orders' })

    expect(await screen.findByText('WW-20260501-ABC123')).toBeInTheDocument()
    expect(screen.getByText('$29.19')).toBeInTheDocument()
    expect(screen.getByText('Paid')).toBeInTheDocument()
  })

  it('says so plainly when there are none', async () => {
    signIn('Customer')
    stubFetch([['/orders', () => []]])

    renderWithProviders(<OrdersPage />, { at: '/orders' })

    expect(await screen.findByText('No orders yet')).toBeInTheDocument()
  })

  it('surfaces a load failure rather than an endless skeleton', async () => {
    signIn('Customer')
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ error: 'Orders unavailable.' }),
      { status: 500, headers: { 'Content-Type': 'application/json' } },
    )))

    renderWithProviders(<OrdersPage />, { at: '/orders' })

    expect(await screen.findByText(/Orders unavailable/)).toBeInTheDocument()
  })
})

/** The review list is loaded with the order list; empty is the healthy case these tests assert. */
const noExceptions = { unconfirmed: [], possibleDuplicates: [] }

describe('AdminOrderPage', () => {
  const summary = {
    id: 'o-1',
    orderNumber: 'WW-20260501-ABC123',
    status: 'Paid',
    total: 29.19,
    itemCount: 2,
    createdAt: '2026-05-01T08:00:00Z',
  }

  const detail = {
    ...summary,
    email: 'jane@example.com',
    subtotal: 20,
    shippingMethod: 'Standard',
    shipping: 7.74,
    taxState: 'CA',
    taxRate: 0.0725,
    tax: 1.45,
    paymentProvider: 'Mock',
    paymentReference: 'mock_1',
    trackingNumber: null,
    items: [{ widgetId: 'w-1', sku: 'WW-001', name: 'Standard Widget', unitPrice: 10, quantity: 2, lineSubtotal: 20 }],
  }

  it('lists recent orders so staff can find one without knowing its id', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => [summary]]])

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    // The regression this page exists for: lookup used to require a GUID nobody has.
    expect(await screen.findByText('WW-20260501-ABC123')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Open' })).toBeInTheDocument()
  })

  it('opening an order shows its detail and fulfilment controls', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    expect(await screen.findByText('jane@example.com')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Mark shipped' })).toBeInTheDocument()
  })

  it('marking shipped posts the status with the tracking number typed in', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      
      ['/admin/orders/o-1/status', () => ({ ...detail, status: 'Shipped', trackingNumber: '1Z-NEW' })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.type(await screen.findByLabelText('Tracking number'), '1Z-NEW')
    await user.click(screen.getByRole('button', { name: 'Mark shipped' }))

    await waitFor(() => {
      const post = calls.find((c) => c.url.includes('/status'))
      expect(JSON.parse(String(post?.init?.body))).toEqual({ status: 'Shipped', trackingNumber: '1Z-NEW' })
    })
  })

  it('sends null rather than an empty string when no tracking was entered', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      
      ['/admin/orders/o-1/status', () => ({ ...detail, status: 'Cancelled' })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.click(screen.getByRole('button', { name: 'Cancel' }))

    await waitFor(() => {
      const post = calls.find((c) => c.url.includes('/status'))
      expect(JSON.parse(String(post?.init?.body))).toEqual({ status: 'Cancelled', trackingNumber: null })
    })
  })

  it('shows the API refusal when a transition is not allowed', async () => {
    signIn('Manager')
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      if (url.includes('/status')) {
        return new Response(JSON.stringify({ error: "Cannot change status from AwaitingPayment to 'Shipped'." }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      if (url.includes('/admin/orders/payment-exceptions')) {
        return new Response(JSON.stringify(noExceptions), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/admin/orders/o-1')) {
        return new Response(JSON.stringify(detail), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify([summary]), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.click(await screen.findByRole('button', { name: 'Mark shipped' }))

    expect(await screen.findByText(/Cannot change status/)).toBeInTheDocument()
  })

  it('says there is nothing to fulfil when the list is empty', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => []]])

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    expect(await screen.findByText('No orders yet')).toBeInTheDocument()
  })

  it('refreshes the list on demand', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => [summary]]])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await screen.findByText('WW-20260501-ABC123')
    const before = calls.filter((c) => c.url.includes('/admin/orders')).length

    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    await waitFor(() => expect(calls.filter((c) => c.url.includes('/admin/orders')).length).toBeGreaterThan(before))
  })

  it('prompts staff to pick an order before showing controls', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => [summary]]])

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    const aside = await screen.findByText('No order selected')
    expect(within(aside.closest('.panel') as HTMLElement).getByText(/Pick an order/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Mark shipped' })).not.toBeInTheDocument()
  })

  it('reports an order it cannot open', async () => {
    signIn('Manager')
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      // The page also loads the review list; without this the generic fallback below would answer it
      // with an order array and the component would blow up on a shape it never asked for.
      if (String(input).includes('/admin/orders/payment-exceptions')) {
        return new Response(JSON.stringify(noExceptions), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (String(input).includes('/admin/orders/o-1')) {
        return new Response(JSON.stringify({ error: 'Order not found.' }), {
          status: 404, headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(JSON.stringify([summary]), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    expect(await screen.findByText('Order not found.')).toBeInTheDocument()
    expect(screen.getByText('No order selected')).toBeInTheDocument()
  })

  it('shows a tracking number the order already carries', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      
      ['/admin/orders/o-1', () => ({ ...detail, status: 'Shipped', trackingNumber: '1Z-EXISTING' })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    // Pre-filled, so re-saving a status does not wipe the number already sent to the customer.
    expect(await screen.findByLabelText('Tracking number')).toHaveValue('1Z-EXISTING')
  })

  it('counts a single order in the singular', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => [summary]]])

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    expect(await screen.findByText(/1 most recent order\./)).toBeInTheDocument()
  })

  it('reports a list failure rather than loading forever', async () => {
    signIn('Manager')
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ error: 'Orders unavailable.' }),
      { status: 500, headers: { 'Content-Type': 'application/json' } },
    )))

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    expect(await screen.findByText('Orders unavailable.')).toBeInTheDocument()
  })

  it('marks an order delivered', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      
      ['/admin/orders/o-1/status', () => ({ ...detail, status: 'Delivered' })],
      ['/admin/orders/o-1', () => ({ ...detail, status: 'Shipped', trackingNumber: '1Z-EXISTING' })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.click(await screen.findByRole('button', { name: 'Delivered' }))

    await waitFor(() => {
      const post = calls.find((c) => c.url.includes('/status'))
      expect(JSON.parse(String(post?.init?.body))).toEqual({ status: 'Delivered', trackingNumber: '1Z-EXISTING' })
    })
  })

  it('falls back to its own messages when failures are not Errors', async () => {
    signIn('Manager')
    let listed = false
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      // The page also loads the review list; without this the generic fallback below would answer it
      // with an order array and the component would blow up on a shape it never asked for.
      if (String(input).includes('/admin/orders/payment-exceptions')) {
        return new Response(JSON.stringify(noExceptions), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (String(input).includes('/admin/orders/o-1')) throw 'network exploded'
      listed = true
      return new Response(JSON.stringify([summary]), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    expect(await screen.findByText('Could not load that order.')).toBeInTheDocument()
    expect(listed).toBe(true)
  })

  it('falls back to its own message when a status update is not an Error', async () => {
    signIn('Manager')
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      // The page also loads the review list; without this the generic fallback below would answer it
      // with an order array and the component would blow up on a shape it never asked for.
      if (String(input).includes('/admin/orders/payment-exceptions')) {
        return new Response(JSON.stringify(noExceptions), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/status')) throw 'network exploded'
      if (url.includes('/admin/orders/o-1')) {
        return new Response(JSON.stringify(detail), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify([summary]), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.click(await screen.findByRole('button', { name: 'Mark shipped' }))

    expect(await screen.findByText('Update failed.')).toBeInTheDocument()
  })

  it('puts an unconfirmed payment in front of staff rather than in a log', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders/payment-exceptions', () => ({
        unconfirmed: [
          {
            id: 'o-1', orderNumber: 'WW-STUCK-1', status: 'AwaitingPayment', total: 41.5, itemCount: 1,
            createdAt: '2026-05-01T10:00:00Z', email: 'jane@example.com', paymentUnconfirmedAt: '2026-05-01T10:00:00Z',
          },
          // A guest order carries no account email, and a row written before the marker existed has
          // no timestamp — neither should break the row or print "undefined" at a customer.
          {
            id: 'o-2', orderNumber: 'WW-STUCK-2', status: 'AwaitingPayment', total: 12, itemCount: 1,
            createdAt: '2026-05-01T10:00:00Z', email: null, paymentUnconfirmedAt: null,
          },
        ],
        possibleDuplicates: [],
      })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    // Named, priced and dated, so staff can judge it without opening anything.
    expect(await screen.findByText(/2 order\(s\) with an unconfirmed payment/)).toBeInTheDocument()
    expect(screen.getByText(/jane@example.com/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'WW-STUCK-2' })).toBeInTheDocument()

    // And the order number opens it: a list you cannot act from is a list nobody uses.
    await user.click(screen.getByRole('button', { name: 'WW-STUCK-1' }))
    expect(await screen.findByText('jane@example.com')).toBeInTheDocument()
  })

  it('flags possible duplicates as a guess, not a verdict', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => ({
        unconfirmed: [],
        possibleDuplicates: [
          { id: 'o-1', orderNumber: 'WW-DUP-1', status: 'Paid', total: 29.19, itemCount: 2, createdAt: '2026-05-01T10:00:00Z', email: 'jane@example.com', paymentUnconfirmedAt: null },
          { id: 'o-2', orderNumber: 'WW-DUP-2', status: 'Paid', total: 29.19, itemCount: 2, createdAt: '2026-05-01T10:02:00Z', email: null, paymentUnconfirmedAt: null },
        ],
      })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })

    expect(await screen.findByText(/2 order\(s\) look like duplicates/)).toBeInTheDocument()

    // Both sides listed, because the decision is which one to refund.
    expect(screen.getByRole('button', { name: 'WW-DUP-1' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'WW-DUP-2' })).toBeInTheDocument()

    // Opening one from the flag is how staff compare them.
    await user.click(screen.getByRole('button', { name: 'WW-DUP-1' }))
    expect(await screen.findByText('jane@example.com')).toBeInTheDocument()
  })

  it('lists a payment that came too late and lets staff refund it', async () => {
    signIn('Manager')
    const late = {
      ...detail, orderNumber: 'WW-LATE-1', status: 'PaymentFailed', paymentReference: 'pi_late',
      latePaymentAt: '2026-05-01T12:30:00Z',
    }
    let refunded = false
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => ({ ...noExceptions, paidLate: refunded ? [] : [late] })],
      ['/admin/orders/o-1/refund', () => {
        refunded = true
        return { ...late, status: 'Refunded', refundedTotal: 29.19 }
      }],
      ['/admin/orders/o-1', () => late],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    expect(await screen.findByText(/1 order\(s\) paid after the order had failed/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'WW-LATE-1' }))
    expect(await screen.findByText(/The payment arrived after this order had failed/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Refund order' }))

    // Dealt with, so it leaves the list and cannot be refunded from here again.
    await waitFor(() => expect(screen.queryByText(/paid after the order had failed/)).not.toBeInTheDocument())
    expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument()
    expect(calls.filter((c) => c.url.includes('/refund'))).toHaveLength(1)
  })

  it('offers no refund for an order that failed and was never paid', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => ({ ...detail, status: 'PaymentFailed', paymentReference: 'pi_1' })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await screen.findByRole('button', { name: 'Mark shipped' })

    expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument()
  })

  it('shows nothing at all when the payment path is healthy', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders', () => [summary]],
    ])

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await screen.findByText('WW-20260501-ABC123')

    // An exception list that is always on screen is one staff learn to ignore.
    expect(screen.queryByText(/unconfirmed payment/)).not.toBeInTheDocument()
    expect(screen.queryByText(/look like duplicates/)).not.toBeInTheDocument()
  })

  it('refunds a paid order and shows it refunded', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1/refund', () => ({ ...detail, status: 'Refunded' })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await user.click(await screen.findByRole('button', { name: 'Refund order' }))

    expect(await screen.findByText('Refunded')).toBeInTheDocument()
    expect(calls.some((c) => c.url.includes('/refund') && c.init?.method === 'POST')).toBe(true)
  })

  it('hides the refund button once an order has shipped', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => ({ ...detail, status: 'Shipped' })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await screen.findByText('jane@example.com')

    // Once goods are in transit the money is only half the question. The API refuses; the UI says so
    // first rather than offering a button that cannot work.
    expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument()
  })

  it('offers the refund on an order that was cancelled after it was paid', async () => {
    signIn('Manager')
    const cancelled = { ...detail, status: 'Cancelled', refundedTotal: 9.19 }
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1/refund', () => ({ ...cancelled, status: 'Refunded', refundedTotal: detail.total })],
      ['/admin/orders/o-1', () => cancelled],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    // Cancelling returned nothing, and staff are told so where they can act on it. The stock already
    // went back, so the promise made for a paid order must not be repeated here.
    expect(await screen.findByText(/Cancelling did not return the money/)).toBeInTheDocument()
    expect(screen.queryByText(/puts the stock back on sale/)).not.toBeInTheDocument()
    expect(screen.getByLabelText('Refund amount')).toHaveAttribute('placeholder', 'Blank refunds the full $20.00')

    await user.click(screen.getByRole('button', { name: 'Refund order' }))

    const posted = calls.find((c) => c.url.includes('/refund'))
    expect(JSON.parse(String(posted?.init?.body))).toEqual({ amount: null })
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument())
  })

  it('hides the refund on a cancelled order that was never charged', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => ({ ...detail, status: 'Cancelled', paymentReference: null })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    await screen.findByText('jane@example.com')

    expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument()
    expect(screen.queryByText(/Cancelling did not return the money/)).not.toBeInTheDocument()
  })

  it('warns on the order itself when its charge was never confirmed', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => ({ ...detail, status: 'AwaitingPayment', paymentUnconfirmedAt: '2026-05-01T10:00:00Z' })],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    expect(await screen.findByText(/never confirmed this charge/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument()
  })

  it('reports a refund the provider could not confirm without changing the order', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      if (url.includes('/refund')) {
        return new Response(JSON.stringify({ error: 'The refund could not be confirmed. Check the provider before retrying.' }), {
          status: 400, headers: { 'Content-Type': 'application/json' },
        })
      }
      if (url.includes('/admin/orders/payment-exceptions')) {
        return new Response(JSON.stringify(noExceptions), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify(detail), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))

    await user.click(await screen.findByRole('button', { name: 'Refund order' }))

    // Told to check the provider, not to try again: a second attempt could pay out twice.
    expect(await screen.findByText(/could not be confirmed/)).toBeInTheDocument()

    // And the order is untouched — marking it refunded over a refund that may not exist would strand
    // the customer's money.
    expect(screen.queryByText('Refunded')).not.toBeInTheDocument()
    expect(screen.getAllByText('Paid').length).toBeGreaterThan(0)
  })

  it('falls back to its own message when a refund fails with a non-Error', async () => {
    signIn('Manager')
    stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/refund')) throw 'network exploded'
      return new Response(JSON.stringify(detail), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))

    await user.click(await screen.findByRole('button', { name: 'Refund order' }))

    expect(await screen.findByText('Refund failed.')).toBeInTheDocument()
  })

  it('refunds part of an order and keeps it paid', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1/refund', () => ({ ...detail, refundedTotal: 5 })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    await user.type(screen.getByLabelText('Refund amount'), '5')
    await user.click(screen.getByRole('button', { name: 'Refund order' }))

    // The typed figure is what gets sent, and the order stays Paid with the amount shown back.
    const posted = calls.find((c) => c.url.includes('/refund'))
    expect(JSON.parse(String(posted?.init?.body))).toEqual({ amount: 5 })
    expect(await screen.findByText('$5.00')).toBeInTheDocument()
  })

  it.each(['$10', '10,50', 'ten', '-5', '0', '1e2', '10.505'])('refuses to refund “%s” rather than everything', async (typed) => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1/refund', () => ({ ...detail, refundedTotal: 5.5 })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))
    const box = screen.getByLabelText('Refund amount')
    await user.type(box, typed)
    await user.click(screen.getByRole('button', { name: 'Refund order' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Nothing was refunded')
    expect(box).toHaveAccessibleDescription(/Enter the amount as a number/)
    expect(calls.some((c) => c.url.includes('/refund'))).toBe(false)

    await user.clear(box)
    await user.type(box, '5.50')
    await user.click(screen.getByRole('button', { name: 'Refund order' }))
    await waitFor(() => expect(calls.some((c) => c.url.includes('/refund'))).toBe(true))
    expect(JSON.parse(String(calls.find((c) => c.url.includes('/refund'))?.init?.body))).toEqual({ amount: 5.5 })
  })

  it('an empty amount refunds the whole remaining balance', async () => {
    signIn('Manager')
    const calls = stubFetch([
      ['/admin/orders/payment-exceptions', () => noExceptions],
      ['/admin/orders/o-1/refund', () => ({ ...detail, status: 'Refunded', refundedTotal: detail.total })],
      ['/admin/orders/o-1', () => detail],
      ['/admin/orders', () => [summary]],
    ])
    const user = userEvent.setup()

    renderWithProviders(<AdminOrderPage />, { at: '/admin/orders' })
    await user.click(await screen.findByRole('button', { name: 'Open' }))

    // The placeholder says what blank means, so nobody has to guess.
    expect(screen.getByLabelText('Refund amount')).toHaveAttribute('placeholder', expect.stringContaining('full'))

    await user.click(screen.getByRole('button', { name: 'Refund order' }))

    const posted = calls.find((c) => c.url.includes('/refund'))
    expect(JSON.parse(String(posted?.init?.body))).toEqual({ amount: null })

    // Fully refunded, so there is nothing left to refund and the control goes away.
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Refund order' })).not.toBeInTheDocument())
    expect(screen.getAllByText('Refunded').length).toBeGreaterThan(0)
  })
})
