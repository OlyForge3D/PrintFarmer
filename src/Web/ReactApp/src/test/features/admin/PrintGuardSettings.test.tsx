import '@testing-library/jest-dom';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { SettingsPage } from '@/features/admin/pages/SettingsPage';

const { get, post } = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('@/services/api/httpClient', () => ({ client: { get, post } }));
vi.mock('@/hooks/useSlicer', () => ({ useSlicer: () => ({ isSlicerAvailable: true }) }));
vi.mock('@/common/hooks/usePageTour', () => ({ usePageTour: () => ({ startTour: vi.fn() }) }));

const url = '/settings/PrintGuard';
const initial = {
  enabled: false, apiUrl: 'https://service.invalid', apiToken: '********',
  requestTimeoutSeconds: 5, captureTimeoutSeconds: 5, rowVersion: 'v1',
};
const obico = { enabled: false, rowVersion: 'obico-1' };
const label = 'Read-scoped API token';

function mount() {
  render(<MemoryRouter><SettingsPage pageKey="failure-detection" /></MemoryRouter>);
}

function edit(name: string, value: string) {
  fireEvent.change(screen.getByLabelText(name), { target: { value } });
}

async function save() {
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Save changes' })); });
  // The real save helper imports the query client asynchronously. Wait for
  // the same pending/settled bar transition an operator sees before retrying.
  await waitFor(() => expect(document.querySelector('[data-testid="admin-save-bar"] button:disabled')).toBeNull());
}

describe('PrintGuard credential editor', () => {
  let dedicatedResponse: Record<string, unknown>;
  beforeEach(() => {
    localStorage.clear();
    dedicatedResponse = { ...initial, encryptedToken: 'must-not-round-trip' };
    get.mockReset().mockImplementation(async (path: string) => {
      if (path === url) return { data: dedicatedResponse };
      if (path === '/settings/metadata') return { data: [{
        key: 'Obico', className: 'ObicoSettings', group: 'Monitoring',
        properties: [{ name: 'enabled', type: 'Boolean', attributes: [], display: { name: 'Enable Obico' } }],
      }] };
      if (path === '/settings/groups') return { data: [{ key: 'Monitoring', displayName: 'Monitoring' }] };
      if (path === '/settings') return { data: { Obico: obico } };
      throw new Error(`Unexpected GET ${path}`);
    });
    post.mockReset().mockImplementation(async (path: string, body: typeof initial) => {
      if (path === '/settings/Obico') return { data: { ...body, rowVersion: 'obico-2' } };
      if (path !== url) throw new Error(`Unexpected POST ${path}`);
      return { data: { ...body, apiToken: body.apiToken ? '********' : '', rowVersion: 'v2', ignored: 'private' } };
    });
  });

  it('loads only the public fields, replaces, retains and clears the token with the accepted revision', async () => {
    mount();
    const token = await screen.findByLabelText(label);
    expect(token).toHaveAttribute('type', 'password');
    expect(token).toHaveValue(initial.apiToken);
    expect(screen.queryByLabelText('Request timeout (seconds)')).toBeNull();
    fireEvent.click(screen.getByRole('radio', { name: /^Everything:/ }));
    const capture = screen.getByLabelText('Capture timeout (seconds)');
    expect(capture).toHaveValue(5);
    expect(capture).toHaveAttribute('min', '1');
    expect(capture).toHaveAttribute('max', '60');
    edit('Request timeout (seconds)', '61');
    await save();
    expect(post).not.toHaveBeenCalled();
    edit('Request timeout (seconds)', '12');

    const apiUrl = 'https://replacement.invalid';
    edit('Service URL', apiUrl);
    await save();
    expect(screen.getAllByText('Replace or clear the API token when changing the PrintGuard service URL.')[0]).toBeVisible();
    expect(post).not.toHaveBeenCalled();

    edit(label, 'fixture-only-replacement');
    await save();
    expect(post).toHaveBeenNthCalledWith(1, url, { ...initial, apiUrl, apiToken: 'fixture-only-replacement', requestTimeoutSeconds: 12 });
    await waitFor(() => expect(screen.queryByTestId('admin-save-bar')).toBeNull());
    expect(screen.getByLabelText(label)).toHaveValue('********');
    fireEvent.click(screen.getByLabelText('Enable PrintGuard'));
    await save();
    const accepted = { ...initial, apiUrl, enabled: true, requestTimeoutSeconds: 12, rowVersion: 'v2' };
    expect(post).toHaveBeenNthCalledWith(2, url, accepted);
    edit(label, '');
    await save();
    expect(post).toHaveBeenNthCalledWith(3, url, { ...accepted, apiToken: '' });
    expect(screen.getByLabelText(label)).toHaveValue('');
    expect(screen.getByLabelText('Enable Obico')).not.toBeChecked();
  });

  it('keeps a rejected PrintGuard draft and settles an adjacent Obico save independently', async () => {
    mount();
    await screen.findByLabelText(label);
    fireEvent.click(screen.getByLabelText('Enable Obico'));
    edit(label, 'fixture-draft');
    post.mockImplementation(async (path: string, body: Record<string, unknown>) => {
      if (path === url) throw { statusCode: 400, data: { message: 'must-not-render' } };
      return { data: { ...body, rowVersion: 'obico-2' } };
    });
    await save();
    expect(post).toHaveBeenCalledWith('/settings/Obico', { ...obico, enabled: true });
    expect(screen.getByText('1 change in PrintGuard')).toBeVisible();
    expect(screen.queryByText(/must-not-render/)).toBeNull();
    expect(screen.getByLabelText(label)).toHaveValue('fixture-draft');
    fireEvent.click(screen.getByRole('button', { name: 'Discard' }));
    expect(screen.getByLabelText(label)).toHaveValue('********');
    expect(screen.getByLabelText('Enable Obico')).toBeChecked();
  });

  it('links invalid fields to their own inline alert and removes both ARIA attributes on correction', async () => {
    mount();
    const token = await screen.findByLabelText(label);
    const service = screen.getByLabelText('Service URL');
    fireEvent.click(screen.getByRole('radio', { name: /^Everything:/ }));
    const request = screen.getByLabelText('Request timeout (seconds)');
    const capture = screen.getByLabelText('Capture timeout (seconds)');

    function expectError(input: HTMLElement, message: string) {
      expect(input).toHaveAttribute('aria-invalid', 'true');
      expect(input).toHaveAttribute('aria-describedby', `${input.id}-error`);
      expect(document.getElementById(`${input.id}-error`)).toHaveAttribute('role', 'alert');
      expect(input).toHaveAccessibleDescription(message);
    }
    function expectCorrected(input: HTMLElement) {
      expect(input).not.toHaveAttribute('aria-invalid');
      expect(input).not.toHaveAttribute('aria-describedby');
      expect(document.getElementById(`${input.id}-error`)).toBeNull();
    }

    edit('Service URL', 'https://replacement.invalid');
    expectError(token, 'Replace or clear the API token when changing the PrintGuard service URL.');
    edit(label, '');
    expectCorrected(token);
    fireEvent.click(screen.getByLabelText('Enable PrintGuard'));
    edit('Service URL', '');
    expectError(service, 'This field is required.');
    edit('Service URL', initial.apiUrl);
    expectCorrected(service);
    edit('Request timeout (seconds)', '0');
    edit('Capture timeout (seconds)', '61');
    expectError(request, 'Minimum is 1');
    expectError(capture, 'Maximum is 60');
    edit('Request timeout (seconds)', '1');
    edit('Capture timeout (seconds)', '60');
    expectCorrected(request);
    expectCorrected(capture);
    expect(post).not.toHaveBeenCalled();
  });

  it('shows the actionable destination rejection from a 400 without publishing arbitrary server fields', async () => {
    const message = 'Replace or clear the API token when changing the PrintGuard service URL.';
    post.mockRejectedValueOnce({ statusCode: 400, data: { message, errors: { 'Obico.enabled': 'unsafe detail' } } });
    mount();
    fireEvent.click(await screen.findByLabelText('Enable PrintGuard'));
    await save();
    expect(post).toHaveBeenCalledWith(url, { ...initial, enabled: true });
    expect(screen.getAllByText(message)[0]).toBeVisible();
    expect(screen.queryByText('unsafe detail')).toBeNull();
    expect(screen.getByLabelText(label)).toHaveValue('********');
  });

  it('locks only PrintGuard while posting and adopts the returned mask even when Obico fails', async () => {
    let complete!: (response: { data: typeof initial }) => void;
    const pending = new Promise<{ data: typeof initial }>(resolve => { complete = resolve; });
    post.mockImplementation(async (path: string) => {
      if (path === url) return pending;
      throw { statusCode: 400, data: { errors: { Obico: 'Obico rejected the change' } } };
    });
    mount();
    const token = await screen.findByLabelText(label);
    const adjacent = screen.getByLabelText('Enable Obico');
    fireEvent.click(adjacent);
    edit(label, 'fixture-only-replacement');
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    await waitFor(() => expect(post).toHaveBeenCalledWith(url, { ...initial, apiToken: 'fixture-only-replacement' }));
    expect(token.closest('[inert]')).not.toBeNull();
    expect(adjacent.closest('[inert]')).toBeNull();

    await act(async () => { complete({ data: { ...initial, rowVersion: 'v2' } }); });
    await waitFor(() => expect(screen.getByLabelText(label)).toHaveValue('********'));
    expect(screen.getByLabelText(label).closest('[inert]')).toBeNull();
    expect(screen.getByText('1 change in ObicoSettings')).toBeVisible();
    expect(adjacent).toBeChecked();
    await save();
    expect(post.mock.calls.filter(([path]) => path === url)).toHaveLength(1);
  });

  it.each([409, 428])('preserves the draft on HTTP %i and requires reload before another POST', async statusCode => {
    mount();
    await screen.findByLabelText(label);
    edit(label, 'fixture-draft');
    post.mockRejectedValueOnce({ statusCode });
    await save();
    const reload = screen.getByRole('button', { name: /Reload settings/ });
    await save();
    expect(post).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText(label)).toHaveValue('fixture-draft');
    dedicatedResponse = { ...initial, rowVersion: 'v3' };
    fireEvent.click(reload);
    await waitFor(() => expect(screen.getByLabelText(label)).toHaveValue('********'));
    edit(label, '');
    await save();
    expect(post).toHaveBeenLastCalledWith(url, { ...initial, rowVersion: 'v3', apiToken: '' });
  });

  it.each([{ rowVersion: '' }, { apiToken: 'unexpected-plaintext' }])('fails closed on malformed credentials without hiding Obico', async overrides => {
    dedicatedResponse = { ...initial, ...overrides };
    mount();
    expect(await screen.findByText('PrintGuard settings unavailable')).toBeVisible();
    expect(screen.queryByLabelText(label)).toBeNull();
    fireEvent.click(screen.getByLabelText('Enable Obico'));
    await save();
    expect(post).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledWith('/settings/Obico', { ...obico, enabled: true });
  });
});
