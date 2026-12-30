@LiveEnvironment
@PropertyValuesAndConfiguration
@VariableResolutionAndAuthoring
Feature: Live variable resolution, authoring IntelliSense, contextual JSON viewer, and deploy preflight
  Exercises the PR 1004 Web UI features end-to-end against a deployed DOrc environment
  using Playwright and cleans up all temporary synthetic resources.

  Background:
    Given the live DOrc environment is enabled and the synthetic regression baseline is provisioned

  @LiveEnvironment
  @PropertyValuesAndConfiguration
  @VariableResolutionAndAuthoring
  Scenario: Variables and Environment Variables UI support dollar IntelliSense, fn sandbox preview, dollar lint, and Where Used
    When I exercise dollar IntelliSense, fn preview, dollar lint, and Where Used across the live Variables and Environment Variables Web UI
    Then the live Variables and Environment Variables UI assertions succeed without page errors

  @LiveEnvironment
  @PropertyValuesAndConfiguration
  @VariableResolutionAndAuthoring
  Scenario: Project RefData UI supports the 4-column Arguments Grid and Contextual JSON Viewer with cross-environment comparison
    When I exercise the Arguments Grid and Contextual JSON Viewer with cross-environment comparison in the live Project RefData Web UI
    Then the live Project RefData UI assertions succeed without page errors

  @LiveEnvironment
  @PropertyValuesAndConfiguration
  @VariableResolutionAndAuthoring
  Scenario: Deploy UI supports preflight missing-variable warnings, Variable Overrides IntelliSense, and aligned override controls
    When I exercise deploy preflight resolution, Variable Overrides IntelliSense, and override row alignment in the live Deploy Web UI
    Then the live Deploy UI assertions succeed without page errors
