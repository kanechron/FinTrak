import { useEffect, useRef, useState } from 'react'
import { usePlaidLink } from 'react-plaid-link'
import { plaidApi, type PlaidItemSummary } from '../../../api/plaid'
import { overlayClass, cardClass, titleClass } from '../../../components/modals/modalTheme'
import { useToast } from '../../../hooks/ToastProvider'

export default function Account() {
  const [items, setItems] = useState<PlaidItemSummary[]>([])
  const [loading, setLoading] = useState(true)
  const [pendingUnlink, setPendingUnlink] = useState<PlaidItemSummary | null>(null)
  const [unlinking, setUnlinking] = useState(false)
  const [error, setError] = useState<string | null>(null)
  // Update-mode (reconnect) state: the item being reconnected and its link token
  const [reconnecting, setReconnecting] = useState<PlaidItemSummary | null>(null)
  const [linkToken, setLinkToken] = useState<string | null>(null)
  const opened = useRef(false)
  const toast = useToast()

  function loadItems() {
    return plaidApi
      .getItems()
      .then(setItems)
      .catch(() => setError('Could not load connected banks.'))
  }

  useEffect(() => {
    loadItems().finally(() => setLoading(false))
  }, [])

  function resetReconnect() {
    setReconnecting(null)
    setLinkToken(null)
    opened.current = false
  }

  // Update mode: the existing access token works again once Link succeeds, so the
  // public token is ignored (no exchange). Syncing clears the item's error status.
  const { open, ready } = usePlaidLink({
    token: linkToken,
    onSuccess: async () => {
      const institutionName = reconnecting?.institutionName ?? 'Bank'
      try {
        await plaidApi.sync()
        await loadItems()
        toast.success({ title: 'Bank reconnected', content: institutionName })
      } catch {
        toast.error({ title: 'Reconnected, but sync failed', content: 'Try Sync again.' })
      } finally {
        resetReconnect()
      }
    },
    onExit: resetReconnect,
  })

  // Open Link once the update-mode token is ready, guarded against StrictMode double-fire
  useEffect(() => {
    if (linkToken && ready && !opened.current) {
      opened.current = true
      open()
    }
  }, [linkToken, ready])

  async function handleReconnect(item: PlaidItemSummary) {
    if (reconnecting) return
    setReconnecting(item)
    try {
      const { link_token } = await plaidApi.getLinkToken(item.id)
      setLinkToken(link_token)
    } catch {
      toast.error({ title: 'Could not start reconnect', content: 'Please try again.' })
      resetReconnect()
    }
  }

  async function handleUnlink() {
    if (!pendingUnlink) return
    setUnlinking(true)
    setError(null)
    try {
      const institutionName = pendingUnlink.institutionName
      await plaidApi.unlink(pendingUnlink.id)
      setItems((prev) => prev.filter((i) => i.id !== pendingUnlink.id))
      setPendingUnlink(null)
      toast.success({ title: 'Bank unlinked', content: institutionName })
    } catch {
      toast.error({ title: 'Failed to unlink bank', content: 'Please try again.' })
    } finally {
      setUnlinking(false)
    }
  }

  return (
    <div>
      <p className="text-[13px] text-ink-3 mb-5">Manage your connected banks.</p>

      {loading && <p className="text-[13px] text-ink-3">Loading...</p>}

      {!loading && items.length === 0 && (
        <p className="text-[13px] text-ink-3">No banks connected.</p>
      )}

      {error && <p className="text-[12.5px] text-bad mb-3">{error}</p>}

      <div className="flex flex-col divide-y divide-line">
        {items.map((item) => {
          const needsReconnect = item.errorCode === 'ITEM_LOGIN_REQUIRED'
          return (
            <div key={item.id} className="flex items-center justify-between py-3">
              <div>
                <p className="text-[13.5px] font-semibold text-ink">{item.institutionName}</p>
                <p className={`text-[12px] ${needsReconnect ? 'text-warn' : 'text-ink-3'}`}>
                  {needsReconnect ? 'Login expired, reconnect to resume syncing' : item.status}
                </p>
              </div>
              <div className="flex gap-1">
                {needsReconnect && (
                  <button
                    onClick={() => handleReconnect(item)}
                    disabled={reconnecting !== null}
                    className="text-[12.5px] font-semibold text-ink hover:bg-ink/5 rounded-lg px-3 py-1.5 transition-colors disabled:opacity-60 disabled:cursor-not-allowed"
                  >
                    {reconnecting?.id === item.id ? 'Reconnecting...' : 'Reconnect'}
                  </button>
                )}
                <button
                  onClick={() => setPendingUnlink(item)}
                  className="text-[12.5px] font-semibold text-bad hover:bg-bad/10 rounded-lg px-3 py-1.5 transition-colors"
                >
                  Unlink
                </button>
              </div>
            </div>
          )
        })}
      </div>

      {pendingUnlink && (
        <div className={overlayClass} onClick={() => !unlinking && setPendingUnlink(null)}>
          <div className={cardClass()} onClick={(e) => e.stopPropagation()}>
            <h2 className={titleClass}>Unlink {pendingUnlink.institutionName}?</h2>
            <p className="text-sm text-ink-2">
              This removes the connection and its accounts from FinTrak. Existing transactions are
              kept. You can reconnect this bank later via Sync.
            </p>
            <div className="flex gap-2 mt-2">
              <button
                onClick={() => setPendingUnlink(null)}
                disabled={unlinking}
                className="flex-1 text-sm font-semibold text-ink-2 border border-line-2 rounded-lg py-2.5 hover:text-ink hover:border-ink-3 transition-colors disabled:opacity-60 disabled:cursor-not-allowed"
              >
                Cancel
              </button>
              <button
                onClick={handleUnlink}
                disabled={unlinking}
                className="flex-1 text-sm font-semibold text-white bg-bad rounded-lg py-2.5 hover:opacity-90 transition-opacity disabled:opacity-60 disabled:cursor-not-allowed"
              >
                {unlinking ? 'Unlinking...' : 'Unlink'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
