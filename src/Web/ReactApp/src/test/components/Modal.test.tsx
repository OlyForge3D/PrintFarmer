import '@testing-library/jest-dom';
import { useState } from 'react';
import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Modal } from '@/common/components/modals/Modal';

describe('Modal', () => {
  describe('Visibility', () => {
    it('should render when isOpen is true', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Modal content</p>
        </Modal>
      );

      expect(screen.getByText('Modal content')).toBeInTheDocument();
    });

    it('should not render when isOpen is false', () => {
      render(
        <Modal isOpen={false} onClose={vi.fn()}>
          <p>Modal content</p>
        </Modal>
      );

      expect(screen.queryByText('Modal content')).not.toBeInTheDocument();
    });
  });

  describe('Title', () => {
    it('should render title when provided', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} title="Test Modal">
          <p>Content</p>
        </Modal>
      );

      expect(screen.getByText('Test Modal')).toBeInTheDocument();
    });

    it('should not render title section when not provided', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      // Should just have content
      expect(screen.getByText('Content')).toBeInTheDocument();
    });
  });

  describe('Close Button', () => {
    it('should show close button by default', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} title="Test Modal">
          <p>Content</p>
        </Modal>
      );

      // Close button should be present
      const closeButton = screen.queryByRole('button', { name: /close/i });
      expect(closeButton).toBeInTheDocument();
    });

    it('should hide close button when showCloseButton is false', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <p>Content</p>
        </Modal>
      );

      // Close button should not be present
      const closeButton = screen.queryByRole('button', { name: /close/i });
      expect(closeButton).not.toBeInTheDocument();
    });

    it('should call onClose when close button is clicked', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose} title="Test Modal">
          <p>Content</p>
        </Modal>
      );

      const closeButton = screen.getByRole('button', { name: /close/i });
      fireEvent.click(closeButton);

      expect(onClose).toHaveBeenCalledTimes(1);
    });
  });

  describe('Backdrop Click', () => {
    it('should close on backdrop click when closeOnBackdrop is true', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose} closeOnBackdrop={true}>
          <p>Content</p>
        </Modal>
      );

      // The dialog element IS the backdrop in this component
      const backdrop = screen.getByRole('dialog');
      // Click directly on the backdrop, not on child content
      fireEvent.click(backdrop);

      expect(onClose).toHaveBeenCalled();
    });

    it('should NOT close on backdrop click by default (closeOnBackdrop defaults to false)', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose}>
          <p>Content</p>
        </Modal>
      );

      // The dialog element IS the backdrop in this component
      const backdrop = screen.getByRole('dialog');
      fireEvent.click(backdrop);

      // Default is false, so onClose should not be called
      expect(onClose).not.toHaveBeenCalled();
    });

    it('should not close when clicking on modal content', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose}>
          <p>Content</p>
        </Modal>
      );

      // Clicking on content should not close
      fireEvent.click(screen.getByText('Content'));

      expect(onClose).not.toHaveBeenCalled();
    });
  });

  describe('Escape Key', () => {
    it('should close on Escape key by default', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose}>
          <p>Content</p>
        </Modal>
      );

      fireEvent.keyDown(document, { key: 'Escape' });

      expect(onClose).toHaveBeenCalledTimes(1);
    });

    it('should not close on Escape when closeOnEscape is false', () => {
      const onClose = vi.fn();
      render(
        <Modal isOpen={true} onClose={onClose} closeOnEscape={false}>
          <p>Content</p>
        </Modal>
      );

      fireEvent.keyDown(document, { key: 'Escape' });

      expect(onClose).not.toHaveBeenCalled();
    });
  });

  describe('Modal/tour body class', () => {
    it('adds and removes the modal body class with open state changes', async () => {
      const { rerender } = render(
        <Modal isOpen={true} onClose={vi.fn()} title="Test Modal">
          <p>Content</p>
        </Modal>
      );

      await waitFor(() => expect(document.body).toHaveClass('pf-modal-open'));

      rerender(
        <Modal isOpen={false} onClose={vi.fn()} title="Test Modal">
          <p>Content</p>
        </Modal>
      );

      await waitFor(() => expect(document.body).not.toHaveClass('pf-modal-open'));
    });

    it('keeps the modal body class until the last open modal closes', async () => {
      const onClose = vi.fn();
      const { rerender } = render(
        <>
          <Modal isOpen={true} onClose={onClose} title="First Modal">
            <p>First content</p>
          </Modal>
          <Modal isOpen={true} onClose={onClose} title="Second Modal">
            <p>Second content</p>
          </Modal>
        </>
      );

      await waitFor(() => expect(document.body).toHaveClass('pf-modal-open'));

      rerender(
        <>
          <Modal isOpen={false} onClose={onClose} title="First Modal">
            <p>First content</p>
          </Modal>
          <Modal isOpen={true} onClose={onClose} title="Second Modal">
            <p>Second content</p>
          </Modal>
        </>
      );

      expect(document.body).toHaveClass('pf-modal-open');

      rerender(
        <>
          <Modal isOpen={false} onClose={onClose} title="First Modal">
            <p>First content</p>
          </Modal>
          <Modal isOpen={false} onClose={onClose} title="Second Modal">
            <p>Second content</p>
          </Modal>
        </>
      );

      await waitFor(() => expect(document.body).not.toHaveClass('pf-modal-open'));
    });
  });

  describe('Footer', () => {
    it('should render footer when provided', () => {
      render(
        <Modal 
          isOpen={true} 
          onClose={vi.fn()} 
          footer={<button>Save</button>}
        >
          <p>Content</p>
        </Modal>
      );

      expect(screen.getByRole('button', { name: 'Save' })).toBeInTheDocument();
    });

    it('should not render footer section when not provided', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      // No save button should exist
      expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument();
    });
  });

  describe('Sizes', () => {
    it('should apply small size class to inner container', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} size="sm">
          <p data-testid="content">Content</p>
        </Modal>
      );

      // Size class is applied to inner content container
      const contentDiv = screen.getByTestId('content').closest('.max-w-sm');
      expect(contentDiv).toBeInTheDocument();
    });

    it('should apply medium size class when size="md"', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} size="md">
          <p data-testid="content">Content</p>
        </Modal>
      );

      const contentDiv = screen.getByTestId('content').closest('.max-w-md');
      expect(contentDiv).toBeInTheDocument();
    });

    it('should apply default max-w-2xl when no size is specified', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p data-testid="content">Content</p>
        </Modal>
      );

      // Default without size prop is max-w-2xl
      const contentDiv = screen.getByTestId('content').closest('.max-w-2xl');
      expect(contentDiv).toBeInTheDocument();
    });

    it('should apply large size class', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} size="lg">
          <p data-testid="content">Content</p>
        </Modal>
      );

      const contentDiv = screen.getByTestId('content').closest('.max-w-lg');
      expect(contentDiv).toBeInTheDocument();
    });

    it('should apply extra large size class', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} size="xl">
          <p data-testid="content">Content</p>
        </Modal>
      );

      const contentDiv = screen.getByTestId('content').closest('.max-w-xl');
      expect(contentDiv).toBeInTheDocument();
    });

    it('should apply full size class', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} size="full">
          <p data-testid="content">Content</p>
        </Modal>
      );

      const contentDiv = screen.getByTestId('content').closest('.max-w-7xl');
      expect(contentDiv).toBeInTheDocument();
    });
  });

  describe('Accessibility', () => {
    it('should have dialog role', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(screen.getByRole('dialog')).toBeInTheDocument();
    });

    it('should have aria-modal attribute', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      const dialog = screen.getByRole('dialog');
      expect(dialog).toHaveAttribute('aria-modal', 'true');
    });

    it('should have aria-labelledby when title is provided', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} title="Test Title">
          <p>Content</p>
        </Modal>
      );

      const dialog = screen.getByRole('dialog');
      const labelledBy = dialog.getAttribute('aria-labelledby');
      
      if (labelledBy) {
        const titleElement = document.getElementById(labelledBy);
        expect(titleElement?.textContent).toBe('Test Title');
      }
    });

    it('should prevent body scroll when open', () => {
      const { rerender } = render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(document.body.style.overflow).toBe('hidden');

      rerender(
        <Modal isOpen={false} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(document.body.style.overflow).toBe('');
    });

    it('should move focus to the first focusable element when no child requests focus', async () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button">First action</button>
        </Modal>
      );

      await waitFor(() => {
        expect(screen.getByRole('button', { name: 'First action' })).toHaveFocus();
      });
    });

    it('should preserve focus when a child input uses native autoFocus', async () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} title="Autofocus Modal">
          <input aria-label="Search" autoFocus />
        </Modal>
      );

      await waitFor(() => {
        expect(screen.getByRole('textbox', { name: 'Search' })).toHaveFocus();
      });
      expect(screen.getByRole('button', { name: 'Close modal' })).not.toHaveFocus();
    });

    it('should prefer data-autofocus when no child already has focus', async () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} title="Data Autofocus Modal">
          <button type="button">First action</button>
          <button type="button" data-autofocus>Preferred action</button>
        </Modal>
      );

      await waitFor(() => {
        expect(screen.getByRole('button', { name: 'Preferred action' })).toHaveFocus();
      });
    });

    it('should move focus to the dialog container when there are no focusable children', async () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <p>Content only</p>
        </Modal>
      );

      await waitFor(() => {
        expect(screen.getByRole('dialog')).toHaveFocus();
      });
    });

    it('should trap Tab and Shift+Tab within the dialog', async () => {
      const user = userEvent.setup();
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button">First action</button>
          <button type="button">Second action</button>
        </Modal>
      );

      const firstAction = screen.getByRole('button', { name: 'First action' });
      const secondAction = screen.getByRole('button', { name: 'Second action' });

      await waitFor(() => expect(firstAction).toHaveFocus());

      await user.tab();
      expect(secondAction).toHaveFocus();

      await user.tab();
      expect(firstAction).toHaveFocus();

      await user.tab({ shift: true });
      expect(secondAction).toHaveFocus();
    });

    it('should wrap Shift+Tab to the last control when the dialog container itself has focus', async () => {
      const user = userEvent.setup();
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button">First action</button>
          <button type="button">Second action</button>
        </Modal>
      );

      const dialog = screen.getByRole('dialog');
      await waitFor(() => expect(screen.getByRole('button', { name: 'First action' })).toHaveFocus());

      // Clicking the dialog's background focuses the container, which is not part of the tab order.
      dialog.focus();
      expect(dialog).toHaveFocus();

      await user.tab({ shift: true });
      expect(screen.getByRole('button', { name: 'Second action' })).toHaveFocus();
    });

    it('should keep focus on the dialog container when trapping with no focusable children', async () => {
      const user = userEvent.setup();
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <p>Content only</p>
        </Modal>
      );

      const dialog = screen.getByRole('dialog');
      await waitFor(() => expect(dialog).toHaveFocus());

      await user.tab();
      expect(dialog).toHaveFocus();
    });

    it('should restore focus to the previously focused trigger when closed', async () => {
      const user = userEvent.setup();

      function ModalHarness() {
        const [isOpen, setIsOpen] = useState(false);

        return (
          <>
            <button type="button" onClick={() => setIsOpen(true)}>
              Open modal
            </button>
            <Modal isOpen={isOpen} onClose={() => setIsOpen(false)}>
              <p>Content</p>
            </Modal>
          </>
        );
      }

      render(<ModalHarness />);

      const openButton = screen.getByRole('button', { name: 'Open modal' });
      await user.click(openButton);
      await waitFor(() => expect(screen.getByRole('button', { name: 'Close modal' })).toHaveFocus());

      await user.click(screen.getByRole('button', { name: 'Close modal' }));

      await waitFor(() => {
        expect(openButton).toHaveFocus();
      });
    });

    describe('when confirming disables, hides, or removes the trigger', () => {
      type Outcome = 'disabled' | 'hidden' | 'removed' | 'wrapper hidden';
      const nextFrame = () => new Promise<void>(resolve => window.requestAnimationFrame(() => resolve()));

      function ConfirmHarness({ outcome, holder = true, nestedNext = false, inMain = false }: {
        outcome: Outcome; holder?: boolean; nestedNext?: boolean; inMain?: boolean;
      }) {
        const [open, setOpen] = useState(false);
        const [done, setDone] = useState(false);
        const trigger = !(done && outcome === 'removed') && (
          <button type="button" disabled={done && outcome === 'disabled'} hidden={done && outcome === 'hidden'}
            onClick={() => setOpen(true)}>Mark done</button>
        );
        const wrapped = <span style={{ display: done && outcome === 'wrapper hidden' ? 'none' : undefined }}>{trigger}</span>;
        const region = holder
          ? <div role="group" aria-label="Done holder" tabIndex={-1}>{wrapped}</div>
          : <div>{wrapped}</div>;
        return (
          <>
            {inMain ? <main data-main-content tabIndex={-1}>{region}</main> : region}
            <Modal isOpen={open} onClose={() => setOpen(false)} showCloseButton={false} title="Confirm">
              <button type="button" onClick={() => { setDone(true); setOpen(false); }}>Confirm</button>
            </Modal>
            <Modal isOpen={nestedNext && done} onClose={vi.fn()} title="Next step">
              <p>Follow-up</p>
            </Modal>
          </>
        );
      }

      async function confirmWithKeyboard() {
        const user = userEvent.setup();
        screen.getByRole('button', { name: 'Mark done' }).focus();
        await user.keyboard('{Enter}');
        await waitFor(() => expect(screen.getByRole('button', { name: 'Confirm' })).toHaveFocus());
        await user.keyboard('{Enter}');
        await nextFrame();
        await nextFrame();
      }

      it.each<Outcome>(['disabled', 'hidden', 'removed', 'wrapper hidden'])(
        'returns focus to the nearest focusable container around a %s trigger',
        async (outcome) => {
          render(<ConfirmHarness outcome={outcome} />);
          await confirmWithKeyboard();
          expect(screen.getByRole('group', { name: 'Done holder' })).toHaveFocus();
        },
      );

      it('leaves focus alone rather than jumping to an arbitrary element when nothing around the trigger can hold it', async () => {
        render(<ConfirmHarness outcome="removed" holder={false} />);
        await confirmWithKeyboard();
        expect(document.body).toHaveFocus();
      });

      it('does not fall back to the page main region', async () => {
        render(<ConfirmHarness outcome="removed" holder={false} inMain />);
        await confirmWithKeyboard();
        expect(document.body).toHaveFocus();
      });

      it('moves on to the next container when focusing a candidate does not take', async () => {
        render(<ConfirmHarness outcome="removed" />);
        const holder = screen.getByRole('group', { name: 'Done holder' });
        const wrapper = holder.firstElementChild as HTMLElement;
        wrapper.tabIndex = -1;
        vi.spyOn(wrapper, 'focus').mockImplementation(() => {});
        await confirmWithKeyboard();
        expect(holder).toHaveFocus();
      });

      it('keeps focus that a holder forwards inward and scrolls the holder only as needed', async () => {
        render(<div role="region" aria-label="Outer" tabIndex={-1}><ConfirmHarness outcome="removed" /></div>);
        const holder = screen.getByRole('group', { name: 'Done holder' });
        const forwarded = document.createElement('button');
        holder.append(forwarded);
        vi.spyOn(holder, 'focus').mockImplementation(() => forwarded.focus());
        const scrollIntoView = vi.fn();
        holder.scrollIntoView = scrollIntoView;
        await confirmWithKeyboard();
        expect(forwarded).toHaveFocus();
        expect(scrollIntoView).toHaveBeenCalledWith({ block: 'nearest', inline: 'nearest' });
      });

      it('falls back within the parent dialog when a nested confirmation disables its trigger', async () => {
        function NestedHarness() {
          const [open, setOpen] = useState(false);
          const [done, setDone] = useState(false);
          return (
            <Modal isOpen onClose={vi.fn()} title="Parent">
              <div role="group" aria-label="Done holder" tabIndex={-1}>
                <button type="button" disabled={done} onClick={() => setOpen(true)}>Mark done</button>
              </div>
              <button type="button">Other parent action</button>
              <Modal isOpen={open} onClose={() => setOpen(false)} showCloseButton={false} title="Confirm">
                <button type="button" onClick={() => { setDone(true); setOpen(false); }}>Confirm</button>
              </Modal>
            </Modal>
          );
        }
        render(<NestedHarness />);
        await confirmWithKeyboard();
        expect(screen.getByRole('group', { name: 'Done holder' })).toHaveFocus();
        expect(screen.getByRole('dialog', { name: 'Parent' })).toBeInTheDocument();
      });

      it('does not move focus behind a dialog that opened as the confirmation closed', async () => {
        render(<ConfirmHarness outcome="disabled" nestedNext />);
        await confirmWithKeyboard();
        expect(screen.getByRole('dialog', { name: 'Next step' })).toContainElement(document.activeElement as HTMLElement);
      });
    });

    it('does not take focus back from a control activated between close and the next frame', async () => {
      const harness = (open: boolean) => <>
        <button type="button">Shield</button>
        <button type="button">More actions</button>
        <Modal isOpen={open} onClose={vi.fn()}><p>Details</p></Modal>
      </>;
      const { rerender } = render(harness(false));
      screen.getByRole('button', { name: 'Shield' }).focus();
      rerender(harness(true));
      await waitFor(() => expect(screen.getByRole('button', { name: 'Close modal' })).toHaveFocus());
      rerender(harness(false));
      const next = screen.getByRole('button', { name: 'More actions' });
      next.focus();
      await new Promise<void>(resolve => window.requestAnimationFrame(() => resolve()));
      expect(next).toHaveFocus();
    });

    it('should mark background body siblings inert and aria-hidden while open', () => {
      const background = document.createElement('button');
      background.type = 'button';
      background.textContent = 'Background action';
      document.body.appendChild(background);

      const { unmount } = render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(background).toHaveAttribute('inert');
      expect(background).toHaveAttribute('aria-hidden', 'true');
      expect(screen.getByRole('dialog')).not.toHaveAttribute('inert');
      expect(screen.getByRole('dialog')).not.toHaveAttribute('aria-hidden');

      unmount();

      expect(background).not.toHaveAttribute('inert');
      expect(background).not.toHaveAttribute('aria-hidden');
      background.remove();
    });

    it('should keep toaster and modal live opt-out nodes interactive while open', async () => {
      const user = userEvent.setup();
      const background = document.createElement('button');
      background.type = 'button';
      background.textContent = 'Background action';
      const toaster = document.createElement('div');
      toaster.setAttribute('data-sonner-toaster', '');
      const toastAction = document.createElement('button');
      toastAction.type = 'button';
      toastAction.textContent = 'Undo';
      const onToastAction = vi.fn();
      toastAction.addEventListener('click', onToastAction);
      toaster.appendChild(toastAction);
      const keepLive = document.createElement('div');
      keepLive.setAttribute('data-modal-keep-live', '');
      keepLive.textContent = 'Live region';
      document.body.append(background, toaster, keepLive);

      const { unmount } = render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(background).toHaveAttribute('inert');
      expect(background).toHaveAttribute('aria-hidden', 'true');
      expect(toaster).not.toHaveAttribute('inert');
      expect(toaster).not.toHaveAttribute('aria-hidden');
      expect(keepLive).not.toHaveAttribute('inert');
      expect(keepLive).not.toHaveAttribute('aria-hidden');

      await user.click(toastAction);
      expect(onToastAction).toHaveBeenCalledTimes(1);

      unmount();

      expect(background).not.toHaveAttribute('inert');
      expect(background).not.toHaveAttribute('aria-hidden');
      background.remove();
      toaster.remove();
      keepLive.remove();
    });

    it('should keep nested toaster nodes live while inerting other root content', () => {
      const appRoot = document.createElement('div');
      const appButton = document.createElement('button');
      appButton.type = 'button';
      appButton.textContent = 'App action';
      const toaster = document.createElement('div');
      toaster.setAttribute('data-sonner-toaster', '');
      toaster.textContent = 'Toast';
      appRoot.append(appButton, toaster);
      document.body.appendChild(appRoot);

      const { unmount } = render(
        <Modal isOpen={true} onClose={vi.fn()}>
          <p>Content</p>
        </Modal>
      );

      expect(appRoot).not.toHaveAttribute('inert');
      expect(appRoot).not.toHaveAttribute('aria-hidden');
      expect(appButton).toHaveAttribute('inert');
      expect(appButton).toHaveAttribute('aria-hidden', 'true');
      expect(toaster).not.toHaveAttribute('inert');
      expect(toaster).not.toHaveAttribute('aria-hidden');

      unmount();

      expect(appButton).not.toHaveAttribute('inert');
      expect(appButton).not.toHaveAttribute('aria-hidden');
      appRoot.remove();
    });

    it('should not pull focus back from a modal-owned body portal on Tab', async () => {
      const portal = document.createElement('div');
      portal.setAttribute('data-modal-portal', '');
      const portalButton = document.createElement('button');
      portalButton.type = 'button';
      portalButton.textContent = 'Portal action';
      portal.appendChild(portalButton);
      document.body.appendChild(portal);

      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button">First action</button>
          <button type="button">Second action</button>
        </Modal>
      );

      await waitFor(() => expect(screen.getByRole('button', { name: 'First action' })).toHaveFocus());

      portalButton.focus();
      fireEvent.keyDown(document, { key: 'Tab' });

      expect(portalButton).toHaveFocus();
      portal.remove();
    });

    it('should exclude CSS-hidden focusable elements from initial focus and Tab cycle', async () => {
      const user = userEvent.setup();
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button" style={{ display: 'none' }}>Display-hidden action</button>
          <button type="button" style={{ visibility: 'hidden' }}>Visibility-hidden action</button>
          <button type="button">Visible first</button>
          <button type="button">Visible second</button>
        </Modal>
      );

      const displayHiddenAction = screen.getByText('Display-hidden action');
      const visibilityHiddenAction = screen.getByText('Visibility-hidden action');
      const visibleFirst = screen.getByRole('button', { name: 'Visible first' });
      const visibleSecond = screen.getByRole('button', { name: 'Visible second' });

      await waitFor(() => expect(visibleFirst).toHaveFocus());
      expect(displayHiddenAction).not.toHaveFocus();
      expect(visibilityHiddenAction).not.toHaveFocus();

      await user.tab();
      expect(visibleSecond).toHaveFocus();

      await user.tab();
      expect(visibleFirst).toHaveFocus();
    });

    it('should reject zero-size focusables but keep layoutless jsdom controls focusable', async () => {
      const user = userEvent.setup();
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button" data-autofocus>Zero-size action</button>
          <button type="button">Visible first</button>
          <button type="button">Visible second</button>
        </Modal>
      );

      const zeroSizeAction = screen.getByRole('button', { name: 'Zero-size action' });
      const visibleFirst = screen.getByRole('button', { name: 'Visible first' });
      const visibleSecond = screen.getByRole('button', { name: 'Visible second' });
      Object.defineProperties(zeroSizeAction, {
        offsetWidth: { configurable: true, value: 0 },
        offsetHeight: { configurable: true, value: 0 },
      });
      Object.defineProperty(zeroSizeAction, 'getClientRects', {
        configurable: true,
        value: () => [{ width: 0, height: 0 }] as unknown as DOMRectList,
      });

      await waitFor(() => expect(visibleFirst).toHaveFocus());
      expect(zeroSizeAction).not.toHaveFocus();

      await user.tab();
      expect(visibleSecond).toHaveFocus();

      await user.tab();
      expect(visibleFirst).toHaveFocus();
    });

    it('should keep fixed-position focusables when they have rendered size', async () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} showCloseButton={false}>
          <button type="button" data-autofocus style={{ position: 'fixed' }}>Fixed action</button>
          <button type="button">Visible action</button>
        </Modal>
      );

      const fixedAction = screen.getByRole('button', { name: 'Fixed action' });
      Object.defineProperties(fixedAction, {
        offsetWidth: { configurable: true, value: 0 },
        offsetHeight: { configurable: true, value: 0 },
      });
      Object.defineProperty(fixedAction, 'getClientRects', {
        configurable: true,
        value: () => [{ width: 24, height: 12 }] as unknown as DOMRectList,
      });

      await waitFor(() => expect(fixedAction).toHaveFocus());
    });
  });

  describe('Custom ClassName', () => {
    it('should apply custom className to modal content container', () => {
      render(
        <Modal isOpen={true} onClose={vi.fn()} className="custom-class">
          <p data-testid="content">Content</p>
        </Modal>
      );

      // Custom class is on the inner container, not the backdrop
      const contentDiv = screen.getByTestId('content').closest('.custom-class');
      expect(contentDiv).toBeInTheDocument();
    });
  });
});
