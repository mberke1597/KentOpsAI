import { useEffect, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { connectOpsHub, type LiveState } from './ops-hub'

/** Keeps the ops hub connected for the lifetime of the calling component and returns its state. */
export function useOpsHub(): LiveState {
  const queryClient = useQueryClient()
  const [state, setState] = useState<LiveState>('connecting')

  useEffect(() => connectOpsHub(queryClient, setState), [queryClient])

  return state
}
