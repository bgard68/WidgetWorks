import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react'
import { ApiError, api } from '../api/client'
import type { CartView } from '../api/types'

const CART_KEY = 'ww.cartId'

interface CartState {
  cart: CartView | null
  itemCount: number
  /** Why the stored cart could not be loaded, so a page does not call it empty. Null once it loads. */
  loadError: string | null
  refresh: () => Promise<void>
  addItem: (widgetId: string, quantity: number) => Promise<void>
  updateItem: (widgetId: string, quantity: number) => Promise<void>
  removeItem: (widgetId: string) => Promise<void>
  clearLocal: () => void
}

const CartContext = createContext<CartState | null>(null)

export function CartProvider({ children }: { children: ReactNode }) {
  const [cart, setCart] = useState<CartView | null>(null)
  const [cartId, setCartId] = useState<string | null>(() => localStorage.getItem(CART_KEY))
  const [loadError, setLoadError] = useState<string | null>(null)

  const store = useCallback((next: CartView) => {
    setCart(next)
    setLoadError(null)
    setCartId(next.id)
    localStorage.setItem(CART_KEY, next.id)
  }, [])

  const refresh = useCallback(async () => {
    if (!cartId) return
    try {
      const next = await api<CartView>(`/cart/${cartId}`)
      setCart(next)
      setLoadError(null)
    } catch (err) {
      // Only "not found" means the basket is gone: a checkout consumed it, or it expired. Any other
      // failure passes, and dropping the id then would lose a basket that is still on the server.
      if (err instanceof ApiError && err.status === 404) {
        localStorage.removeItem(CART_KEY)
        setCartId(null)
        setCart(null)
        setLoadError(null)
        return
      }
      setLoadError(err instanceof Error ? err.message : 'Could not load your cart.')
    }
  }, [cartId])

  useEffect(() => {
    void refresh()
  }, [refresh])

  const value = useMemo<CartState>(() => ({
    cart,
    itemCount: cart?.itemCount ?? 0,
    loadError,
    refresh,
    async addItem(widgetId, quantity) {
      const next = await api<CartView>('/cart/items', { method: 'POST', body: { cartId, widgetId, quantity } })
      store(next)
    },
    async updateItem(widgetId, quantity) {
      if (!cartId) return
      const next = await api<CartView>(`/cart/${cartId}/items/${widgetId}`, { method: 'PUT', body: { quantity } })
      store(next)
    },
    async removeItem(widgetId) {
      if (!cartId) return
      const next = await api<CartView>(`/cart/${cartId}/items/${widgetId}`, { method: 'DELETE' })
      store(next)
    },
    clearLocal() {
      localStorage.removeItem(CART_KEY)
      setCartId(null)
      setCart(null)
      setLoadError(null)
    },
  }), [cart, cartId, loadError, refresh, store])

  return <CartContext.Provider value={value}>{children}</CartContext.Provider>
}

export function useCart(): CartState {
  const ctx = useContext(CartContext)
  if (!ctx) throw new Error('useCart must be used within CartProvider')
  return ctx
}
