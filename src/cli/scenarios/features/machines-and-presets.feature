Feature: Machines and presets
  A machine is a computer and the input it sits on in each switch; "wkvm all <machine>" switches every one of them
  to it. A preset is a named set of inputs, applied with "wkvm apply <preset>". Both are found by name, and every
  switch is checked before any is asked: if one can't take a request, none is.

  Background:
    Given a new switch with 2 inputs, input 2 labelled "Work PC"

  Scenario: A machine and a preset are listed with their switches' inputs
    Given a machine on input 2 of the switch
    And a preset of input 1 of the switch
    When wkvm lists the machines
    Then the list shows the machine with "<switch>=2 (Work PC)"
    When wkvm lists the presets
    Then the list shows the preset with "<switch>=1"

  @unreachable
  Scenario: Switching all to a machine whose switch can't be reached asks no switch
    Given a machine on input 2 of the switch
    When wkvm switches all to the machine
    Then wkvm exits 1 and says "xiao-unreachable"

  @presses
  Scenario: wkvm all --wait switches every switch to the machine
    Given the switch is connected
    And a machine on input 2 of the switch
    When wkvm switches all to the machine and waits
    Then wkvm exits 0 and says "done"
    And the switch shows input 2

  @presses
  Scenario: wkvm apply --wait applies a preset
    Given the switch is connected
    And a preset of input 2 of the switch
    When wkvm applies the preset and waits
    Then wkvm exits 0 and says "done"
    And the switch shows input 2
