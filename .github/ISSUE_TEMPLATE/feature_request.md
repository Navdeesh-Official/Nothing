name: Feature request
description: Suggest an improvement, customization, or new real-time workflow
labels: ["enhancement"]
body:
  - type: textarea
    id: summary
    attributes:
      label: Feature idea
      description: Describe the feature and the problem it solves.
    validations:
      required: true
  - type: textarea
    id: workflow
    attributes:
      label: Example usage / voice command
      placeholder: "For example: 'Watch my screen and count ...' or 'Add a keyboard shortcut for ...'"
  - type: textarea
    id: alternatives
    attributes:
      label: Additional context or mockups
