/** Stands in for the empty-cart message when the cart could not be loaded, which is not the same thing. */
export function CartLoadError({ message, onRetry }: { message: string; onRetry: () => void }) {
  return (
    <div className="empty">
      <span className="empty-ico" aria-hidden="true">🛒</span>
      <h2>We couldn&apos;t load your cart</h2>
      <p>{message}</p>
      <p>Your items have not been removed.</p>
      <button type="button" className="btn btn-primary" onClick={onRetry}>Try again</button>
    </div>
  )
}
