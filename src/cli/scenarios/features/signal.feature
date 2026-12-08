Feature: The HDMI signal
  wkvm shows the HDMI signal a switch's serial log reports: on the output, and on each input where the log says so.
  A machine can expect a signal on a switch; while it is the active input and the signal falls short, wkvm shows the
  switch and the machine as degraded, with the reason and what usually brings it back. "wkvm machine set <machine>
  --expect-current" takes the expected signal from the live one. Fields the log doesn't report stay unknown.

  On the image's InMemory driver (@presses) input 1 sends 4K120 4:4:4 over FRL with DSC, and input 2 sends 4K120
  4:2:0 over TMDS, as fortress did after its fallback on 2026-12-09.
  There a switch tells its signal from the start, so an unknown signal shows only where the switch can't be reached.

  Background:
    Given a new switch with 2 inputs, input 2 labelled "Work PC"

  @unreachable
  Scenario: A switch whose log has told nothing shows an unknown signal
    When wkvm gets the switch
    Then wkvm exits 0 and says "SIGNAL  unknown"

  Scenario: A machine with no expected signal says so
    Given a machine on input 2 of the switch
    When wkvm gets the machine
    Then wkvm exits 0 and says "EXPECTED  -"

  @unreachable
  Scenario: --expect-current refuses while no switch shows the machine's signal
    Given a machine on input 2 of the switch
    When wkvm sets the machine's expected signal from the current one
    Then wkvm exits 1 and says "no switch the machine sits on shows its signal"

  @presses
  Scenario: --expect-current takes the live signal, and the machine then checks ok
    Given the switch is connected
    And a machine on input 1 of the switch
    When wkvm switches all to the machine and waits
    And wkvm sets the machine's expected signal from the current one
    Then wkvm exits 0
    When wkvm gets the machine
    Then wkvm says "EXPECTED  <switch>: 3840x2160 120 Hz 4:4:4 24-bit FRL 2 DSC"
    And wkvm says "SIGNAL    <switch>: ok"
    When wkvm gets the switch
    Then wkvm says "SIGNAL  3840x2160 120 Hz 4:4:4 24-bit FRL 2 DSC"

  @presses
  Scenario: A machine on an input that sends less than it expects is degraded
    Given the switch is connected
    And a machine on input 1 of the switch
    When wkvm switches all to the machine and waits
    And wkvm sets the machine's expected signal from the current one
    And wkvm moves the machine to input 2 of the switch
    And wkvm switches all to the machine and waits
    And wkvm gets the machine
    Then wkvm says "SIGNAL    <switch>: degraded"
    And wkvm says "4:2:0 instead of 4:4:4"
    And wkvm says "TMDS instead of FRL"
    And wkvm says "Replug the HDMI cable at the PC."
    When wkvm gets the switch
    Then wkvm says "degraded"

  @presses
  Scenario: --clear-expected removes the expected signal
    Given the switch is connected
    And a machine on input 1 of the switch
    When wkvm switches all to the machine and waits
    And wkvm sets the machine's expected signal from the current one
    And wkvm clears the machine's expected signal
    And wkvm gets the machine
    Then wkvm says "EXPECTED  -"
