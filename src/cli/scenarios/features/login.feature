Feature: Checking the login
  "wkvm login --check" tells whether wkvm can use the server, without logging in: it asks the server and says who
  it is signed in as, or to run "wkvm login".

  Scenario: wkvm login --check accepts a working token and refuses one the server doesn't know
    When wkvm checks its login
    Then wkvm exits 0 and says "Logged in to"
    When wkvm checks its login with a token the server doesn't know
    Then wkvm exits 1 and says "does not accept the login"
