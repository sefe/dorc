@LiveEnvironment
@TerraformCatalogue
@EphemeralEnvironments
Feature: Ephemeral Environments, Unified Deploy, Module Catalog, and Deployment Definitions Web UI
  In order to verify every major feature of unified deployments and ephemeral environments from the real user interface
  As a DOrc user
  I want the live Deploy, Ephemeral Policies, Module Catalog, and Deployment Definitions pages to work end-to-end in the browser without errors

  Background:
    Given the live DOrc environment is enabled and the synthetic regression baseline is provisioned

  @LiveEnvironment @TerraformCatalogue @EphemeralEnvironments
  Scenario: Navigate the live Ephemeral Policies, Inline Ephemeral Deploy Panel, Module Catalog, and Deployment Definitions UIs
    Given a synthetic ephemeral policy is configured for the synthetic project
    When the user exercises the live Deploy ephemeral panel, Project Blueprints, Module Catalog, and Deployment Definitions pages in the browser
    Then each page loads cleanly with expected controls and zero browser or notification errors
