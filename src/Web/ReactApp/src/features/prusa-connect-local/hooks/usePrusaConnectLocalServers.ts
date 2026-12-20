import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiClient } from '@/services/api';
import type {
  CreatePrusaConnectLocalServerRequest,
  PrusaConnectLocalConnectionTestRequest,
  PrusaConnectLocalConnectionTestResult,
  PrusaConnectLocalDevice,
  PrusaConnectLocalResolutionCandidate,
  PrusaConnectLocalServer,
  PrusaConnectLocalSyncResult,
  ResolvePrusaConnectLocalDeviceRequest,
  UpdatePrusaConnectLocalServerRequest,
} from '@/types/api';

const BASE_PATH = '/prusa-connect-local/servers';
const LIST_STALE_TIME_MS = 30_000;

export const prusaConnectLocalKeys = {
  all: ['prusa-connect-local-servers'] as const,
  list: () => [...prusaConnectLocalKeys.all, 'list'] as const,
  devices: (serverId: string) => [...prusaConnectLocalKeys.all, serverId, 'devices'] as const,
  candidates: (serverId: string, deviceRowId: string) =>
    [...prusaConnectLocalKeys.all, serverId, 'devices', deviceRowId, 'candidates'] as const,
};

export function usePrusaConnectLocalServers() {
  return useQuery<PrusaConnectLocalServer[]>({
    queryKey: prusaConnectLocalKeys.list(),
    queryFn: async () => (await apiClient.get<PrusaConnectLocalServer[]>(BASE_PATH)).data,
    staleTime: LIST_STALE_TIME_MS,
  });
}

export function usePrusaConnectLocalDevices(serverId: string | null) {
  return useQuery<PrusaConnectLocalDevice[]>({
    queryKey: prusaConnectLocalKeys.devices(serverId ?? ''),
    queryFn: async () => (await apiClient.get<PrusaConnectLocalDevice[]>(`${BASE_PATH}/${serverId}/devices`)).data,
    enabled: !!serverId,
    staleTime: LIST_STALE_TIME_MS,
  });
}

export function useCreatePrusaConnectLocalServer() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async (request: CreatePrusaConnectLocalServerRequest) =>
      (await apiClient.post<PrusaConnectLocalServer>(BASE_PATH, request)).data,
    onSuccess: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.list() }),
  });
}

export function useUpdatePrusaConnectLocalServer() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async ({ id, request }: { id: string; request: UpdatePrusaConnectLocalServerRequest }) =>
      (await apiClient.put<PrusaConnectLocalServer>(`${BASE_PATH}/${id}`, request)).data,
    // Device rows carry derived server names, so every cached ledger may change.
    onSuccess: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.all }),
  });
}

export function useSyncPrusaConnectLocalServer() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async (id: string) => (await apiClient.post<PrusaConnectLocalSyncResult>(`${BASE_PATH}/${id}/sync`)).data,
    onSettled: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.all }),
  });
}

export function useTestPrusaConnectLocalConnection() {
  return useMutation({
    mutationFn: async (request: PrusaConnectLocalConnectionTestRequest) =>
      (await apiClient.post<PrusaConnectLocalConnectionTestResult>(`${BASE_PATH}/test-connection`, request)).data,
  });
}

export function useRetryPrusaConnectLocalDevice() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async ({ serverId, deviceRowId }: { serverId: string; deviceRowId: string }) =>
      (await apiClient.post<PrusaConnectLocalDevice>(`${BASE_PATH}/${serverId}/devices/${deviceRowId}/retry`)).data,
    onSuccess: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.all }),
  });
}

export function usePrusaConnectLocalResolutionCandidates(serverId: string, deviceRowId: string) {
  return useQuery<PrusaConnectLocalResolutionCandidate[]>({
    queryKey: prusaConnectLocalKeys.candidates(serverId, deviceRowId),
    queryFn: async () =>
      (await apiClient.get<PrusaConnectLocalResolutionCandidate[]>(
        `${BASE_PATH}/${serverId}/devices/${deviceRowId}/resolution-candidates`,
      )).data,
    // Busy state changes quickly; always read it fresh when the dialog opens.
    staleTime: 0,
  });
}

export function useResolvePrusaConnectLocalDevice() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async ({ serverId, deviceRowId, request }: { serverId: string; deviceRowId: string; request: ResolvePrusaConnectLocalDeviceRequest }) =>
      // 204 when the change committed but the device row was deleted concurrently; callers refetch either way.
      (await apiClient.post<PrusaConnectLocalDevice | ''>(`${BASE_PATH}/${serverId}/devices/${deviceRowId}/resolve`, request)).data || null,
    onSettled: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.all }),
  });
}

export function useUndoPrusaConnectLocalResolution() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: async ({ serverId, deviceRowId }: { serverId: string; deviceRowId: string }) =>
      (await apiClient.post<PrusaConnectLocalDevice | ''>(`${BASE_PATH}/${serverId}/devices/${deviceRowId}/undo-resolve`)).data || null,
    onSettled: () => queryClient.invalidateQueries({ queryKey: prusaConnectLocalKeys.all }),
  });
}
