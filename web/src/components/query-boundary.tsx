import type { ReactNode } from 'react'
import { Banner } from '@astryxdesign/core/Banner'
import { Button } from '@astryxdesign/core/Button'
import { Spinner } from '@astryxdesign/core/Spinner'
import type { QueryLike } from '../api/dashboard'
import { dash } from '../i18n/dash'

/** Renders loading and error states for a query, then `children(data)`. */
export function QueryBoundary<T>({
  query,
  children,
}: {
  query: QueryLike<T>
  children: (data: T) => ReactNode
}) {
  if (query.isPending) return <Spinner label={dash.loading} />
  if (query.isError || query.data === undefined) {
    return (
      <Banner
        status="error"
        title={dash.error}
        endContent={<Button label={dash.retry} onClick={() => void query.refetch()} />}
      />
    )
  }
  return <>{children(query.data)}</>
}
