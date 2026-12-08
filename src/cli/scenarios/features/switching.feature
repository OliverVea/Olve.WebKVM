Feature: Switching an input
  A person or an agent lists the switches and changes a switch's input with wkvm, by the input's number or its
  label. wkvm answers once the request is accepted and prints its id; with --wait it waits until the switch shows
  the input. Each scenario adds a test switch of its own and removes it at the end.

  Background:
    Given a new switch with 2 inputs, input 2 labelled "Work PC"

  Scenario: wkvm switches lists the switch with its labels
    When wkvm lists the switches
    Then the list shows the switch with "2 Work PC"

  @unreachable
  Scenario: A switch whose XIAO can't be reached refuses at once
    When wkvm switches it to "Work PC"
    Then wkvm exits 1 and says "xiao-unreachable"

  @presses
  Scenario: Without --wait, wkvm prints the request, and wkvm wait follows it
    Given the switch is connected
    When wkvm switches it to "2"
    Then wkvm exits 0 and prints a request id
    When wkvm waits for that request
    Then wkvm exits 0 and says "done"
    And the switch shows input 2

  @presses
  Scenario: With --wait, wkvm waits until the switch shows the input
    Given the switch is connected
    When wkvm switches it to "Work PC" and waits
    Then wkvm exits 0 and says "done"
    And the switch shows input 2
