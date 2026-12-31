import { useCallback, useEffect, useState } from 'react'
import { api } from '../../api/client'
import type { OrderSummary, OrderView, PaymentExceptions } from '../../api/types'
import { StatusPill } from '../../components/StatusPill'
import { PanelSkeleton } from '../../components/Skeleton'
import { ExceptionList } from '../../components/ExceptionList'
import { RefundForm } from '../../components/RefundForm'
import { dateTimeFmt as dateFmt, money } from '../../lib/format'

export function AdminOrderPage() {
  const [orders, setOrders] = useState<OrderSummary[] | null>(null)
  const [exceptions, setExceptions] = useState<PaymentExceptions | null>(null)
  const [order, setOrder] = useState<OrderView | null>(null)
  const [tracking, setTracking] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  // The list is the entry point. Looking an order up by GUID was the only way in before, and
  // nobody has a GUID to hand — so staff could not actually find an order.
  const loadList = useCallback(() => {
    api<OrderSummary[]>('/admin/orders')
      .then(setOrders)
      .catch((e) => setError(e.message))

    // Loaded with the list rather than hidden behind a tab. An order holding stock over an unknown
    // payment, or a customer charged twice, is not something staff should have to go looking for —
    // and on a healthy day it renders nothing at all.
    api<PaymentExceptions>('/admin/orders/payment-exceptions')
      .then(setExceptions)
      .catch((e) => setError(e.message))
  }, [])

  useEffect(() => { loadList() }, [loadList])

  async function open(id: string) {
    setError(null)
    setBusy(true)
    try {
      const o = await api<OrderView>(`/admin/orders/${id}`)
      setOrder(o)
      setTracking(o.trackingNumber ?? '')
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not load that order.')
    } finally {
      setBusy(false)
    }
  }

  async function refund(amount: number | null) {
    /* v8 ignore next -- the refund button only renders in the branch where an order loaded */
    if (!order) return
    setError(null)
    setBusy(true)
    try {
      const o = await api<OrderView>(`/admin/orders/${order.id}/refund`, { method: 'POST', body: { amount } })
      setOrder(o)
      loadList()
    } catch (err) {
      // A refund the provider could not confirm lands here. The server's message says to check the
      // provider rather than to try again, because a second attempt could pay out twice.
      setError(err instanceof Error ? err.message : 'Refund failed.')
    } finally {
      setBusy(false)
    }
  }

  async function setStatus(status: string) {
    /* v8 ignore next -- the buttons that call this only render in the branch where an order loaded */
    if (!order) return
    setError(null)
    setBusy(true)
    try {
      const o = await api<OrderView>(`/admin/orders/${order.id}/status`, {
        method: 'POST',
        body: { status, trackingNumber: tracking || null },
      })
      setOrder(o)
      loadList()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Update failed.')
    } finally {
      setBusy(false)
    }
  }

  // Cancelling moves no money, so an order cancelled after it was paid still holds the customer's.
  // One that was never charged has no payment reference. The API applies the same rule.
  const cancelledAfterPaying = order?.status === 'Cancelled' && Boolean(order.paymentReference)

  // Its stock went back on sale when it failed, so the order cannot go ahead and the money is owed back.
  const paidTooLate = order?.status === 'PaymentFailed' && Boolean(order.latePaymentAt)

  return (
    <>
      <div className="pagehead">
        <div>
          <div className="admin-head">
            <span className="admin-tag">Admin</span>
            <h1>Orders</h1>
          </div>
          <p>
            {orders ? `${orders.length} most recent ${orders.length === 1 ? 'order' : 'orders'}.` : 'Loading orders…'}
            {' '}Select one to update its fulfilment status and tracking.
          </p>
        </div>
        <button type="button" className="btn btn-secondary" onClick={loadList} disabled={busy}>Refresh</button>
      </div>

      {error && <p className="alert alert-err" style={{ marginBottom: 14 }}>{error}</p>}

      <ExceptionList
        orders={exceptions?.paidLate}
        tone="err"
        headline="paid after the order had failed."
        when={(o) => o.latePaymentAt}
        whenLabel="paid"
        busy={busy}
        onOpen={open}
      >
        The customer has been charged but the order did not go ahead, and its stock is back on sale.
        Open each one and refund it.
      </ExceptionList>

      <ExceptionList
        orders={exceptions?.unconfirmed}
        tone="err"
        headline="with an unconfirmed payment."
        when={(o) => o.paymentUnconfirmedAt}
        whenLabel="since"
        busy={busy}
        onOpen={open}
      >
        The provider never said whether these were charged, so each is holding its stock until
        reconciliation finds out. If one stays here, check the provider and settle it by hand.
      </ExceptionList>

      <ExceptionList
        orders={exceptions?.possibleDuplicates}
        tone="warn"
        headline="look like duplicates."
        when={(o) => o.createdAt}
        busy={busy}
        onOpen={open}
      >
        Same customer, same total, placed close together. A guess rather than a verdict — open them
        and refund one if it was a mistake.
      </ExceptionList>

      <div className="confirm-grid">
        <div>
          {!orders ? (
            <PanelSkeleton lines={6} />
          ) : orders.length === 0 ? (
            <div className="empty">
              <span className="empty-ico" aria-hidden="true">🧾</span>
              <h2>No orders yet</h2>
              <p>Orders placed in the store will appear here.</p>
            </div>
          ) : (
            <div className="table-wrap">
              <table className="table">
                <thead>
                  <tr>
                    <th>Order</th><th>Placed</th><th>Status</th>
                    <th className="num">Items</th><th className="num">Total</th><th></th>
                  </tr>
                </thead>
                <tbody>
                  {orders.map((o) => (
                    <tr key={o.id} className={order?.id === o.id ? 'on' : undefined}>
                      <td className="strong nums">{o.orderNumber}</td>
                      <td className="small muted">{dateFmt.format(new Date(o.createdAt))}</td>
                      <td><StatusPill status={o.status} /></td>
                      <td className="num nums">{o.itemCount}</td>
                      <td className="num nums">{money(o.total)}</td>
                      <td>
                        <button type="button" className="btn btn-secondary btn-sm" disabled={busy} onClick={() => open(o.id)}>
                          Open
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>

        <aside className="summary">
          {!order ? (
            <div className="panel">
              <div className="panel-body">
                <h3>No order selected</h3>
                <p className="muted small" style={{ marginTop: 6 }}>
                  Pick an order from the list to see its detail and change its status.
                </p>
              </div>
            </div>
          ) : (
            <div className="panel">
              <div className="panel-head">
                <div className="row" style={{ justifyContent: 'space-between' }}>
                  <h2>{order.orderNumber}</h2>
                  <StatusPill status={order.status} />
                </div>
              </div>
              <div className="panel-body stack">
                <div className="sumrow"><span>Customer</span><span>{order.email}</span></div>
                <div className="sumrow"><span>Shipping</span><span>{order.shippingMethod}</span></div>
                <div className="sumrow"><span>Items</span><span>{order.items.length}</span></div>
                <div className="sumrow total"><span>Total</span><span>{money(order.total)}</span></div>

                <label className="field">
                  <span>Tracking number</span>
                  <input value={tracking} onChange={(e) => setTracking(e.target.value)} placeholder="1Z999AA10123456784" />
                </label>

                {order.paymentUnconfirmedAt && (
                  <p className="alert alert-err small">
                    The provider never confirmed this charge. The order is holding stock and cannot
                    ship until reconciliation settles it.
                  </p>
                )}

                {paidTooLate && (
                  <p className="alert alert-err small">
                    The payment arrived after this order had failed. The order cannot go ahead: refund
                    the customer below.
                  </p>
                )}

                <div className="row">
                  <button className="btn btn-solid btn-sm" disabled={busy} onClick={() => setStatus('Shipped')}>Mark shipped</button>
                  <button className="btn btn-secondary btn-sm" disabled={busy} onClick={() => setStatus('Delivered')}>Delivered</button>
                  <button className="btn btn-danger btn-sm" disabled={busy} onClick={() => setStatus('Cancelled')}>Cancel</button>
                </div>

                {/* Only a paid order can be refunded here, one cancelled after it was paid, or a failed
                    one paid too late: once it ships, money is half the question and the rest is a
                    returns workflow. Hiding the button says so before the API has to. */}
                {order.refundedTotal > 0 && (
                  <div className="sumrow"><span>Refunded</span><span>{money(order.refundedTotal)}</span></div>
                )}

                {(order.status === 'Paid' || cancelledAfterPaying || paidTooLate) && (
                  // The key empties the box after a refund, and when another order is opened.
                  <RefundForm
                    key={`${order.id}-${order.refundedTotal}`}
                    owed={order.total - order.refundedTotal}
                    busy={busy}
                    onRefund={refund}
                  />
                )}

                <p className="help">
                  Marking shipped or cancelled emails the customer.
                  {order.status === 'Paid' && ' Refunding returns the full total and puts the stock back on sale.'}
                  {cancelledAfterPaying && ' Cancelling did not return the money: refund it here. The stock is already back on sale.'}
                  {paidTooLate && ' Refunding emails the customer. The stock is already back on sale.'}
                </p>
              </div>
            </div>
          )}
        </aside>
      </div>
    </>
  )
}
