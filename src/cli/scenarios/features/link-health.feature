Feature: Link health
  wkvm shows an input whose source keeps training its link but sends no picture (a PC whose display sleeps) as "no
  video", and an output whose link to the monitor doesn't train as "failing", with the reason and what usually brings
  it back. Neither is a signal mismatch: a machine's signal check stays pending while either lasts.

  On the image's InMemory driver (@presses) input 3's picture can't be trained to the monitor and input 4's PC sleeps,
  in the lines test-kvm logged on 2026-12-09 (the output from 09:29, input 1 overnight).

  Background:
    Given a new switch with 4 inputs, input 2 labelled "Work PC"

  @presses
  Scenario: An input whose PC sleeps shows no video
    Given the switch is connected
    When wkvm gets the switch
    Then wkvm exits 0 and says "4: no video"

  @presses
  Scenario: An output that can't reach the monitor is failing
    Given the switch is connected
    When wkvm switches it to "3" and waits
    And wkvm gets the switch
    Then wkvm says "failing"
    And wkvm says "OUTPUT  failing: Can't reach the monitor. Power-cycle the monitor or replug its HDMI."

  @presses
  Scenario: The output stops failing once its link trains
    Given the switch is connected
    When wkvm switches it to "3" and waits
    And wkvm switches it to "1" and waits
    And wkvm gets the switch
    Then wkvm says "transmitting"
    And wkvm doesn't say "failing"

  @presses
  Scenario: A machine on an input with no video is pending, not degraded
    Given the switch is connected
    And a machine on input 1 of the switch
    When wkvm switches all to the machine and waits
    And wkvm sets the machine's expected signal from the current one
    And wkvm moves the machine to input 4 of the switch
    And wkvm switches all to the machine and waits
    And wkvm gets the machine
    Then wkvm says "SIGNAL    <switch>: pending"
