import { useId, useState } from 'react'
import { money } from '../lib/format'

/** Dollars, and cents if there are any. No sign, currency symbol or comma. */
const AMOUNT = /^\d+(\.\d{1,2})?$/

interface Props {
  /** What is left to give back. */
  owed: number
  busy: boolean
  /** Null means all of it. */
  onRefund: (amount: number | null) => void
}

export function RefundForm({ owed, busy, onRefund }: Props) {
  const [amount, setAmount] = useState('')
  const [invalid, setInvalid] = useState(false)
  const errorId = useId()

  function submit() {
    // An empty box means the whole remaining balance, which is what a staff member clicking the
    // button expects. So what cannot be read as a figure must stop here: sent as "no amount", a
    // mistyped partial refund would give back everything.
    const typed = amount.trim()
    const readable = typed === '' || (AMOUNT.test(typed) && Number(typed) > 0)
    setInvalid(!readable)
    if (readable) onRefund(typed ? Number(typed) : null)
  }

  return (
    <>
      <label className="field">
        <span>Refund amount</span>
        <input
          value={amount}
          onChange={(e) => setAmount(e.target.value)}
          placeholder={`Blank refunds the full ${money(owed)}`}
          inputMode="decimal"
          aria-invalid={invalid}
          aria-describedby={invalid ? errorId : undefined}
        />
      </label>
      {invalid && (
        <p id={errorId} role="alert" className="alert alert-err small">
          Enter the amount as a number, such as 10.50, or leave it blank to refund everything. Nothing was refunded.
        </p>
      )}
      <div className="row">
        <button className="btn btn-danger btn-sm" disabled={busy} onClick={submit}>Refund order</button>
      </div>
    </>
  )
}
