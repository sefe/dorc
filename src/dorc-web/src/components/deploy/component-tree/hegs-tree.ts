import { css, LitElement } from 'lit';
import './hegs-tree-node';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { TreeNode } from './TreeNode';
import { HegsTreeNode } from './hegs-tree-node';
import { TreeAction } from './TreeAction';

@customElement('hegs-tree')
export class HegsTree extends LitElement {
  private selected: HegsTreeNode | undefined = undefined;

  @property({ type: Array }) data: TreeNode[] | undefined;

  @property({ type: Array }) actions: TreeAction[] = [];

  @property({ type: Boolean }) componentsLoading = false;

  @property({ type: Boolean }) selectable = false;

  @property({ type: String }) selectedPath = '';

  constructor() {
    super();
    this.addEventListener('select', this._selectNode as EventListener);
  }

  static get styles() {
    return css`
      :host {
        display: block;
        min-width: 0;
      }

      .tree-root {
        width: 700px;
        max-width: 100%;
      }

      .tree-root.selectable {
        width: 100%;
      }

      .small-loader {
        border: 2px solid #f3f3f3; /* Light grey */
        border-top: 2px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 12px;
        height: 12px;
        animation: spin 2s linear infinite;
      }

      @keyframes spin {
        0% {
          transform: rotate(0deg);
        }
        100% {
          transform: rotate(360deg);
        }
      }
    `;
  }

  render() {
    return html`
      ${
        this.componentsLoading
          ? html` <div class="small-loader"></div> `
          : html`
              <div class="tree-root ${this.selectable ? 'selectable' : ''}">
                <div style="padding: 3px"></div>
                ${this.data?.map(
                  (child: TreeNode) => html`
                    <hegs-tree-node
                      id="hegs-tree-node"
                      .data="${child}"
                      .checked="${child.checked}"
                      .indeterminate="${child.indeterminate}"
                      .actions="${this.actions}"
                      .selectable="${this.selectable}"
                      .selectedPath="${this.selectedPath}"
                    ></hegs-tree-node>
                  `
                )}
                <div style="padding: 3px"></div>
              </div>
            `
      }
    `;
  }

  public getCheckedComponents(): HegsTreeNode[] {
    const output: HegsTreeNode[] = [];
    const treeRoot = this.shadowRoot?.querySelectorAll(
      '[id=hegs-tree-node]'
    ) as NodeListOf<HegsTreeNode>;
    treeRoot?.forEach(rootElem => {
      if (rootElem.data?.disabled) {
        return;
      }
      if (rootElem.checked && !rootElem.hasDisabledDescendants()) {
        output.push(rootElem);
        console.log(`Adding component to deploy ${rootElem.data.name}`);
      } else if (rootElem.checked || rootElem.indeterminate) {
        const descendants = rootElem.getCheckedComponents(); // this will be a flat list
        descendants.forEach(descendant => {
          if (descendant.checked && !descendant.data?.disabled) {
            output.push(descendant);
            console.log(`Adding component to deploy ${descendant.data.name}`);
          }
        });
      }
    });
    return output;
  }

  public getCheckedComponentNames(): string[] {
    const names: string[] = [];
    this._collectCheckedNames(this.data ?? [], names);
    return names;
  }

  private _collectCheckedNames(nodes: TreeNode[], names: string[]) {
    for (const node of nodes) {
      if (node.checked) {
        names.push(node.name);
      } else if (node.children?.length > 0) {
        this._collectCheckedNames(node.children, names);
      }
    }
  }

  /**
   * Called when the `select` event is fired from an internal node.
   *
   * @param {CustomEvent} e An event object.
   */
  _selectNode(e: CustomEvent) {
    if (this.selected) {
      this.selected.classList.remove('selected');
    }

    const origin = e
      .composedPath()
      .find(
        (el): el is HegsTreeNode =>
          el instanceof HTMLElement && el.tagName === 'HEGS-TREE-NODE'
      );

    if (origin) {
      this.selected = origin;
      this.selected.classList.add('selected');
    } else {
      this.selected = undefined;
    }
  }

  ResetCheckedStates() {
    const elems = this.shadowRoot?.querySelectorAll('[id=hegs-tree-node]');
    elems?.forEach(elem => {
      const node = elem as HegsTreeNode;
      node.ResetCheckedStates();
    });
  }
}
