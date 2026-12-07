import type { Meta, StoryObj } from '@storybook/preact-vite';
import { PermissionPrompt } from '@/ai/components/PermissionPrompt';

// The mid-turn permission prompt for an ACP agent's `session/request_permission` (#2086 Task 2, ADR
// 0027 rule 4): the agent's own options, verbatim, each with its kind. The @storybook/addon-a11y axe
// pass guards each state's accessibility.

const meta = {
  title: 'Panels/PermissionPrompt',
  component: PermissionPrompt,
  parameters: { layout: 'padded' },
  args: {
    request: {
      sessionId: 's1',
      toolCall: { toolCallId: 'tc-1', title: 'Write ordering/order.koi', kind: 'edit' },
      options: [
        { optionId: 'a1', name: 'Allow', kind: 'allow_once' },
        { optionId: 'a2', name: 'Always allow edits', kind: 'allow_always' },
        { optionId: 'r1', name: 'Reject', kind: 'reject_once' },
      ],
    },
    onChoose: () => {},
  },
} satisfies Meta<typeof PermissionPrompt>;

export default meta;
type Story = StoryObj<typeof meta>;

/** An edit request offering allow-once, session allow-always and reject. */
export const EditRequest: Story = {};

/** A terminal command with only once-options and no tool kind. */
export const CommandWithoutKind: Story = {
  args: {
    request: {
      sessionId: 's1',
      toolCall: { toolCallId: 'tc-2', title: 'npm test' },
      options: [
        { optionId: 'a1', name: 'Run it', kind: 'allow_once' },
        { optionId: 'r1', name: 'Do not run', kind: 'reject_always' },
      ],
    },
  },
};
