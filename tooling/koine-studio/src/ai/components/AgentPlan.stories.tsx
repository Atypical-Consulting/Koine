import type { Meta, StoryObj } from '@storybook/preact-vite';
import { AgentPlan } from '@/ai/components/AgentPlan';

// An ACP agent's live plan (#2229): the latest `plan` update as a checklist in the streaming turn.
// The @storybook/addon-a11y axe pass guards each state's accessibility.

const meta = {
  title: 'Panels/AgentPlan',
  component: AgentPlan,
  parameters: { layout: 'padded' },
  args: {
    entries: [
      { content: 'Read the billing model', priority: 'medium', status: 'completed' },
      { content: 'Add the Invoice aggregate with its invariants', priority: 'high', status: 'in_progress' },
      { content: 'Validate the model', priority: 'low', status: 'pending' },
    ],
  },
} satisfies Meta<typeof AgentPlan>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A plan mid-way: one step done, one running (high priority), one still to do. */
export const InProgress: Story = {};

/** Every step completed. */
export const Done: Story = {
  args: {
    entries: [
      { content: 'Read the billing model', priority: 'medium', status: 'completed' },
      { content: 'Validate the model', priority: 'low', status: 'completed' },
    ],
  },
};
