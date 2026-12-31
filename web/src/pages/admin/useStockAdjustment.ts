import { useRef, useState } from 'react'
import { ApiError, api } from '../../api/client'
import type { WidgetView } from '../../api/types'

/** A change that may or may not have been made. */
export interface UnconfirmedChange {
  id: string
  name: string
  delta: number
}

/**
 * Whether the change certainly was not made, so that the next press is a new one.
 *
 * A 400 or 409 is the answer to the change itself. Being signed out, not allowed or too fast only means
 * that this request was turned away: that says nothing about an earlier one with the same key.
 */
function certainlyNotMade(err: unknown, isRetry: boolean): boolean {
  if (!(err instanceof ApiError)) return false
  if (err.status === 400 || err.status === 409) return true
  return !isRetry && [401, 403, 429].includes(err.status)
}

/**
 * Adjusts a widget's stock so that pressing the button again after a lost answer cannot apply the
 * change twice.
 *
 * Each intended change (this widget, this amount) gets one key, and the server makes a change once per
 * key. The key is kept until the server settles it, by making the change or refusing it. Any other
 * failure, such as a dropped connection or a 5xx, says nothing about whether the stock moved, and then
 * sending the same key again is what makes another press safe.
 */
export function useStockAdjustment() {
  // A ref, as in CheckoutPage: it has to survive re-renders without causing one.
  const keys = useRef(new Map<string, string>())
  const [adjusting, setAdjusting] = useState<ReadonlySet<string>>(new Set())
  const [unconfirmed, setUnconfirmed] = useState<UnconfirmedChange[]>([])

  /** Rejects with whatever the request failed with, once the key has been kept or dropped. */
  async function adjust(widget: WidgetView, delta: number): Promise<void> {
    const change = `${widget.id}:${delta}`
    const earlier = keys.current.get(change)
    const key = earlier ?? crypto.randomUUID()
    keys.current.set(change, key)

    setUnconfirmed((changes) => changes.filter((c) => c.id !== change))
    setAdjusting((ids) => new Set(ids).add(widget.id))
    try {
      await api(`/admin/catalog/widgets/${widget.id}/inventory`, {
        method: 'POST',
        headers: { 'Idempotency-Key': key },
        body: { quantityOnHandDelta: delta },
      })
      keys.current.delete(change)
    } catch (err) {
      if (certainlyNotMade(err, earlier !== undefined)) keys.current.delete(change)
      else setUnconfirmed((changes) => [...changes, { id: change, name: widget.name, delta }])
      throw err
    } finally {
      setAdjusting((ids) => new Set([...ids].filter((id) => id !== widget.id)))
    }
  }

  return {
    adjust,
    /** True while a change to this widget is on its way. */
    isAdjusting: (widgetId: string) => adjusting.has(widgetId),
    /** Changes that may or may not have been made, each until it is sent again: their keys are kept as long. */
    unconfirmed,
  }
}
