import type { ReactNode } from 'react'
import type { OrderSummary } from '../api/types'
import { dateTimeFmt, money } from '../lib/format'

interface Props {
  /** Undefined while loading, and when the API is too old to send this list. */
  orders?: OrderSummary[]
  tone: 'err' | 'warn'
  /** Follows the count, as in "2 order(s) look like duplicates." */
  headline: string
  /** The date that matters for this list, which an order may not have. */
  when: (order: OrderSummary) => string | null | undefined
  whenLabel?: string
  busy: boolean
  onOpen: (id: string) => void
  /** What it means and what staff should do. */
  children: ReactNode
}

/** Orders on the payment path that need a person, each one a click away. Nothing at all when there are none. */
export function ExceptionList({ orders, tone, headline, when, whenLabel, busy, onOpen, children }: Props) {
  if (!orders?.length) return null

  return (
    <div className={`alert alert-${tone}`} style={{ display: 'block', marginBottom: 14 }}>
      <strong>{orders.length} order(s) {headline}</strong>{' '}
      {children}
      <ul className="bare small" style={{ marginTop: 6 }}>
        {orders.map((o) => {
          const date = when(o)
          return (
            <li key={o.id}>
              <button type="button" className="btn-link" disabled={busy} onClick={() => onOpen(o.id)}>{o.orderNumber}</button>
              {` — ${money(o.total)}`}
              {o.email ? ` · ${o.email}` : ''}
              {date ? ` · ${whenLabel ? `${whenLabel} ` : ''}${dateTimeFmt.format(new Date(date))}` : ''}
            </li>
          )
        })}
      </ul>
    </div>
  )
}
